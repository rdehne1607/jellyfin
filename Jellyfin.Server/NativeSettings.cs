#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MediaStorage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace MediaOAuth
{
    internal static class NativeSettings
    {
        private static readonly object Gate = new();
        private static readonly string[] Fields = "Mode Bucket Prefix Region Endpoint Access Secret Session PathStyle ISSUER RESOURCE TOKEN_URL INTROSPECTION_URL CLIENT_ID CLIENT_SECRET SCOPE ALLOWED_CLIENTS TARGETS LOGIN_ID LOGIN_SECRET SUBJECT USER_ID AUTHORIZE_URL USERINFO_URL JELLY_CLIENTS JELLY_USERS JELLY_SCOPE SCIM_MODE SCIM_DIRECTORY SCIM_DIRECTORY_TOKEN SCIM_PROVISIONING_TOKEN SCIM_SCOPE SCIM_PAGE SCIM_FILTER SCIM_GROUPS SCIM_ISSUER SCIM_EXTERNAL".Split(' ');
        private static readonly Dictionary<string, string[]> Secrets = new()
        {
            ["Secret"] = new[] { "Endpoint", "Region", "Access" },
            ["Session"] = new[] { "Endpoint", "Region", "Access" },
            ["CLIENT_SECRET"] = new[] { "TOKEN_URL", "ISSUER", "CLIENT_ID" },
            ["LOGIN_SECRET"] = new[] { "ISSUER", "TOKEN_URL", "LOGIN_ID" },
            ["SCIM_DIRECTORY_TOKEN"] = new[] { "SCIM_DIRECTORY" },
            ["SCIM_PROVISIONING_TOKEN"] = Array.Empty<string>()
        };

        private static string App;
        private static string DirectoryPath;
        private static string Admin;
        private static string Active;
        private static FileStream Instance;
        private static Dictionary<string, string> Current = new();

        private static readonly Dictionary<string, string> ScimValues = new();

        internal static bool HasScimOverride => ScimValues.ContainsKey("SCIM_MODE");

        internal static void ConfigureScim(Jellyfin.Api.Scim.ScimOptions options)
        {
            string Read(string name) => ScimValues.TryGetValue("SCIM_" + name, out var value) ? value : string.Empty;
            var mode = Read("MODE");
            if (mode.Length == 0)
            {
                return;
            }

            options.Enabled = mode == "enabled";
            options.DirectoryUrl = Read("DIRECTORY");
            options.DirectoryToken = Read("DIRECTORY_TOKEN");
            options.ProvisioningToken = Read("PROVISIONING_TOKEN");
            options.DirectoryScope = Read("SCOPE");
            options.Filter = Read("FILTER");
            options.PageSize = int.TryParse(Read("PAGE"), out var size) ? size : 100;
            options.SyncGroups = Read("GROUPS") == "yes";
            options.OAuthIssuer = Read("ISSUER");
            options.SubjectAttribute = Read("EXTERNAL") == "yes" ? "externalId" : "id";
        }

        private static string RandomHex() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

        private static void SaveFile(string path, string value)
        {
            var tmp = path + "." + RandomHex();
            try
            {
                File.WriteAllText(tmp, value);
                Restrict(tmp, "600");
                File.Move(tmp, path, true);
            }
            finally
            {
                File.Delete(tmp);
            }
        }

        private static void Restrict(string path, string mode)
        {
            if (OperatingSystem.IsWindows()) return;
#if NET7_0_OR_GREATER
            File.SetUnixFileMode(path, (UnixFileMode)Convert.ToInt32(mode, 8));
#else
            var info = new System.Diagnostics.ProcessStartInfo("/bin/chmod") { UseShellExecute = false };
            info.ArgumentList.Add(mode);
            info.ArgumentList.Add(path);
            using var process = System.Diagnostics.Process.Start(info);
            process.WaitForExit();
            if (process.ExitCode != 0) throw new IOException("Cannot secure settings.");
#endif
        }

        private static string Root(Dictionary<string, string> config)
        {
            if (string.IsNullOrEmpty(config.GetValueOrDefault("Mode"))) return "";
            var id = SHA256.HashData(Encoding.UTF8.GetBytes(config.GetValueOrDefault("Endpoint") + "\n" + config["Bucket"] + "\n" + config["Prefix"]));
            return Path.Combine(DirectoryPath, "store-" + Convert.ToHexString(id, 0, 12).ToLowerInvariant(), "objects");
        }

        internal static void Load(string name)
        {
            App = name;
            var parent = Environment.GetEnvironmentVariable("MEDIA_SETTINGS_DIR") ??
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify), "media-native");
            if (!Path.IsPathFullyQualified(parent)) throw new IOException("Expected an absolute settings path.");
            DirectoryPath = Path.Combine(parent, name);
            Directory.CreateDirectory(DirectoryPath);
            if (new DirectoryInfo(DirectoryPath).LinkTarget != null) throw new IOException("Unsafe settings path.");
            Restrict(DirectoryPath, "700");
            Instance = new FileStream(Path.Combine(DirectoryPath, "instance.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var key = Path.Combine(DirectoryPath, "admin.key");
            if (!File.Exists(key)) SaveFile(key, RandomHex() + "\n");
            Admin = File.ReadAllText(key).Trim();
            if (Admin.Length != 64) throw new IOException("Invalid settings key.");
            Console.Error.WriteLine(name + " administrator key file: " + key);
            var path = Path.Combine(DirectoryPath, "settings.json");
            if (File.Exists(path)) Current = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
            foreach (var field in Fields) Current.TryAdd(field, "");
            Validate(Current);
            foreach (var field in Fields.Where(k => Current[k].Length > 0 && k.ToUpperInvariant() == k))
            {
                if (field.StartsWith("SCIM_", StringComparison.Ordinal))
                {
                    ScimValues[field] = Current[field];
                }
                else
                {
                    Environment.SetEnvironmentVariable("MEDIA_OAUTH_" + field, Current[field]);
                }
            }

            Active = Root(Current);
            if (Active.Length > 0)
            {
                MediaStore.Configure(Current, Active);
                AppDomain.CurrentDomain.ProcessExit += (_, _) =>
                {
                    try { MediaStore.Flush(); }
                    catch (Exception) { Console.Error.WriteLine("S3 shutdown flush failed."); }
                };
            }

            if (Environment.GetEnvironmentVariable("MEDIA_PRIMARY_REQUIRED") == "1")
            {
                if (Active.Length == 0) throw new IOException("Primary S3 storage is required.");
                MediaStore.Test(Current);
            }
        }

        private static bool SafeUrl(string text, bool endpoint = false)
        {
            return Uri.TryCreate(text, UriKind.Absolute, out var url) && url.Host.Length > 0 &&
                url.UserInfo.Length == 0 && url.Query.Length == 0 && url.Fragment.Length == 0 &&
                (!endpoint || url.AbsolutePath == "/") &&
                (url.Scheme == "https" || (endpoint && url.IsLoopback && url.Scheme == "http"));
        }

        private static void Validate(Dictionary<string, string> f)
        {
            void Require(params string[] names)
            {
                foreach (var k in names)
                    if (f[k].Length == 0) throw new InvalidDataException("Missing " + k);
            }

            if (f["Mode"] != "")
            {
                if (f["Mode"] != "primary" && f["Mode"] != "primary-ro")
                    throw new InvalidDataException("Select a primary storage mode.");
                Require("Bucket", "Region", "Prefix", "Access", "Secret");
                if (f["Endpoint"] != "" && !SafeUrl(f["Endpoint"], true)) throw new InvalidDataException("Invalid S3 endpoint.");
                if (f["Prefix"].Split('/').Any(s => s.Length == 0 || s.StartsWith('.') || s.Contains('\\')) ||
                    !System.Text.RegularExpressions.Regex.IsMatch(f["Bucket"], "^[a-z0-9][a-z0-9.-]{1,61}[a-z0-9]$") ||
                    !System.Text.RegularExpressions.Regex.IsMatch(f["Region"], "^[a-z0-9-]+$"))
                    throw new InvalidDataException("Invalid bucket, region or prefix.");
            }

            foreach (var k in new[] { "ISSUER", "RESOURCE", "TOKEN_URL", "INTROSPECTION_URL", "SCIM_DIRECTORY", "SCIM_ISSUER" })
                if (f[k] != "" && !SafeUrl(f[k])) throw new InvalidDataException("Invalid HTTPS URL for " + k);
            if (f["RESOURCE"].EndsWith('/')) throw new InvalidDataException("Remove the trailing slash from the public URL.");
            if (f["LOGIN_ID"] != "")
            {
                Require("ISSUER", "RESOURCE", "LOGIN_SECRET");
                if (App == "jellyfin") Require("JELLY_CLIENTS", "JELLY_USERS");
                else Require("SUBJECT");
                if (App == "Ombi") Require("USER_ID");
            }

            if (f["ALLOWED_CLIENTS"] != "" || f["TARGETS"] != "") Require("CLIENT_ID", "CLIENT_SECRET", "TOKEN_URL");
            if (f["ALLOWED_CLIENTS"] != "") Require("ISSUER", "RESOURCE", "SCOPE", "INTROSPECTION_URL");
            if (f["TARGETS"] != "" && JsonSerializer.Deserialize<Dictionary<string, string>>(f["TARGETS"]).Any(t => !SafeUrl(t.Key) || string.IsNullOrWhiteSpace(t.Value)))
                throw new InvalidDataException("Invalid OAuth targets.");
            if (f["JELLY_CLIENTS"] != "" && JsonSerializer.Deserialize<Dictionary<string, string>>(f["JELLY_CLIENTS"]).Count == 0)
                throw new InvalidDataException("Invalid platform client map.");
            if (f["JELLY_USERS"] != "")
            {
                var users = JsonSerializer.Deserialize<List<Dictionary<string, string>>>(f["JELLY_USERS"]);
                if (users.Count == 0 || users.Any(u => string.IsNullOrEmpty(u.GetValueOrDefault("Subject")) || !Guid.TryParse(u.GetValueOrDefault("UserId"), out _)))
                    throw new InvalidDataException("Invalid Jellyfin subject bindings.");
            }

            if (f["SCIM_MODE"] != "" && f["SCIM_MODE"] != "enabled" && f["SCIM_MODE"] != "disabled")
                throw new InvalidDataException("Invalid SCIM mode.");
            if (App == "jellyfin" && f["SCIM_MODE"] == "enabled")
            {
                var push = f["SCIM_PROVISIONING_TOKEN"];
                var methods = (f["SCIM_DIRECTORY_TOKEN"] == "" ? 0 : 1) + (f["SCIM_SCOPE"] == "" ? 0 : 1);
                if ((f["SCIM_DIRECTORY"] == "" ? methods != 0 || push == "" : methods != 1) ||
                    (push.Length != 0 && (push.Length < 32 || push.Any(char.IsWhiteSpace) ||
                    push == f["SCIM_DIRECTORY_TOKEN"] || push == f["CLIENT_SECRET"] || push == f["LOGIN_SECRET"])))
                    throw new InvalidDataException("Invalid SCIM credentials.");
                if (f["SCIM_PAGE"] != "" && (!int.TryParse(f["SCIM_PAGE"], out var page) || page < 1 || page > 1000))
                    throw new InvalidDataException("Invalid SCIM page size.");
            }
        }

        private static string Call(string action, string value)
        {
            if (action == "page" || action == "script")
            {
                using var reader = new StreamReader(typeof(NativeSettings).Assembly.GetManifestResourceStream(action == "page" ? "MediaSettings.html" : "MediaSettings.js"));
                return reader.ReadToEnd();
            }

            lock (Gate)
            {
                try
                {
                    using var document = JsonDocument.Parse(value);
                    var request = document.RootElement;
                    var key = request.GetProperty("key").GetString();
                    if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(Admin), Encoding.UTF8.GetBytes(key)))
                        throw new InvalidDataException("Invalid administrator key.");
                    var operation = request.GetProperty("action").GetString();
                    var status = "Ready";
                    if (operation == "save" || operation == "test")
                    {
                        var revision = request.TryGetProperty("revision", out var rev) ? rev.GetString() : "";
                        if (revision != Current.GetValueOrDefault("revision", "")) throw new InvalidDataException("Reload settings before saving.");
                        var raw = JsonSerializer.Deserialize<Dictionary<string, string>>(request.GetProperty("config").GetRawText());
                        var next = Fields.ToDictionary(k => k, k => raw.GetValueOrDefault(k, "").Trim());
                        foreach (var secret in Secrets)
                        {
                            if (next[secret.Key] == "" && raw.GetValueOrDefault("clear" + secret.Key) != "yes")
                            {
                                if (Current[secret.Key] != "" && secret.Value.Any(field => next[field] != Current[field]))
                                    throw new InvalidDataException("Re-enter or clear " + secret.Key + " before changing its destination.");
                                next[secret.Key] = Current[secret.Key];
                            }
                        }

                        Validate(next);
                        if (operation == "test")
                        {
                            if (next["Mode"] == "") throw new InvalidDataException("Choose a storage mode.");
                            MediaStore.Test(next);
                            status = "Bucket listing succeeded.";
                        }
                        else
                        {
                            next["revision"] = RandomHex();
                            SaveFile(Path.Combine(DirectoryPath, "settings.json"), JsonSerializer.Serialize(next));
                            Current = next;
                            status = "Saved. Restart to apply settings.";
                        }
                    }
                    else if (operation == "flush")
                    {
                        MediaStore.Flush();
                        status = "Pending writes flushed.";
                    }
                    else if (operation != "status" && operation != "load") throw new InvalidDataException("Unknown action.");

                    var view = Fields.ToDictionary(k => k, k => Secrets.ContainsKey(k) && Current[k] != "" ? "saved" : Current[k]);
                    return JsonSerializer.Serialize(new { app = App, path = Root(Current), status, config = operation == "load" || operation == "save" ? view : null,
                        revision = Current.GetValueOrDefault("revision", ""), direct = Active.Length > 0, restart = Active != Root(Current) || operation == "save" });
                }
                catch (InvalidDataException ex) { return JsonSerializer.Serialize(new { error = ex.Message }); }
                catch (Exception) { return "{\"error\":\"Check settings, permissions and S3 connectivity.\"}"; }
            }
        }

        internal static void Use(IApplicationBuilder app)
        {
            app.Use(async (context, next) =>
            {
                var req = context.Request;
                var script = req.Path == "/media-settings.js";
                if (!script && req.Path != "/media-settings")
                {
                    await next().ConfigureAwait(false);
                    return;
                }

                var res = context.Response;
                res.Headers["Cache-Control"] = "no-store";
                res.Headers["X-Frame-Options"] = "DENY";
                res.Headers["X-Content-Type-Options"] = "nosniff";
                if (HttpMethods.IsGet(req.Method))
                {
                    res.ContentType = script ? "application/javascript" : "text/html; charset=utf-8";
                    await res.WriteAsync(Call(script ? "script" : "page", string.Empty), context.RequestAborted).ConfigureAwait(false);
                    return;
                }

                if (!HttpMethods.IsPost(req.Method) || script || req.ContentLength == null || req.ContentLength > 65536 ||
                    !string.Equals(req.ContentType, "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
                {
                    res.StatusCode = 400;
                    return;
                }

                var form = await req.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
                res.ContentType = "application/json";
                await res.WriteAsync(Call("api", form["payload"].ToString()), context.RequestAborted).ConfigureAwait(false);
            });
        }
    }
}
