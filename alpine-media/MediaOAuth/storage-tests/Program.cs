using System.Reflection;

using System.Text.Json;
string app = args[2];
var path = Path.GetFullPath(args[3]);
var hostName = app switch { "jellyfin" => "jellyfin", "Ombi" => "Ombi", _ => app + ".Host" };
var host = Assembly.LoadFrom(Path.Combine(path, hostName + ".dll"));
var settings = host.GetType("MediaOAuth.NativeSettings", true);
const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
settings.GetMethod("Load", flags).Invoke(null, new object[] { app });
var key = File.ReadAllText(Path.Combine(Environment.GetEnvironmentVariable("MEDIA_SETTINGS_DIR"), app, "admin.key")).Trim();
var response = (string)settings.GetMethod("Call", flags).Invoke(null, new object[] { "api", JsonSerializer.Serialize(new { key, action = "load" }) });
if(response.Contains("test-secret")) throw new Exception("secret disclosure");
if (app == "jellyfin")
{
    var config = JsonSerializer.Deserialize<Dictionary<string,string>>(JsonDocument.Parse(response).RootElement.GetProperty("config"));
    config["Secret"] = "";
    config["SCIM_MODE"] = "enabled";
    config["SCIM_DIRECTORY"] = "https://directory.example/scim/v2";
    string push = Guid.NewGuid().ToString("N"), pull = Guid.NewGuid().ToString("N");
    config["SCIM_PROVISIONING_TOKEN"] = push;
    config["SCIM_DIRECTORY_TOKEN"] = pull;
    string revision = "";
    JsonElement Save()
    {
        var json = (string)settings.GetMethod("Call", flags).Invoke(null, new object[] { "api", JsonSerializer.Serialize(new { key, action = "save", config, revision }) });
        if (json.Contains(push) || json.Contains(pull) || json.Contains("test-secret")) throw new Exception("SCIM secret disclosure");
        return JsonDocument.Parse(json).RootElement;
    }
    revision = Save().GetProperty("revision").GetString();
    config["SCIM_PROVISIONING_TOKEN"] = config["SCIM_DIRECTORY_TOKEN"] = "";
    var retained = Save();
    if (retained.GetProperty("config").GetProperty("SCIM_DIRECTORY_TOKEN").GetString() != "saved") throw new Exception("credential not retained");
    revision = retained.GetProperty("revision").GetString();
    config["SCIM_DIRECTORY"] = "https://other.example/scim/v2";
    if (!Save().TryGetProperty("error", out _)) throw new Exception("SCIM token redirected");
}
var root = JsonDocument.Parse(response).RootElement.GetProperty("path").GetString();
if(root != args[0] || Directory.Exists(root)) throw new Exception("bad root");
var dll = Assembly.LoadFrom(Path.Combine(path, args[4] + ".dll"));
var store = dll.GetType("MediaStorage.MediaStore", true);
object Run(string name, params object[] values) => store.GetMethod(name).Invoke(null, values);
var entries = (IEnumerable<string>)Run("Entries", root, false, true);
if (!entries.Contains(root + "/artist/track.flac")) throw new Exception("listing");
using (var input = (Stream)Run("Open", root + "/artist/track.flac", FileMode.Open))
{
    if (input.ReadByte() != 'a' || input.Length < 2) throw new Exception("read");
}
if (args[1] == "primary")
{
    var dest = root + "/test-net/ä.txt";
    Run("CreateFolder", Path.GetDirectoryName(dest));
    Run("WriteText", dest, "Hello!");
    using (var stream = (Stream)Run("Open", dest, FileMode.OpenOrCreate))
    {
        stream.Seek(2, SeekOrigin.Begin);
        stream.WriteByte(88);
        stream.Flush();
    }
    Run("Transfer", dest, dest + "2", true, false);
    if ((string)Run("ReadText", dest + "2") != "HeXlo!") throw new Exception("write");
    using (var large = (Stream)Run("Open", dest, FileMode.CreateNew))
    {
        large.WriteByte(42);
        large.Seek((16 << 20) + 9, SeekOrigin.Begin);
        large.WriteByte(23);
    }
    using (var large = (Stream)Run("Open", dest, FileMode.Open))
    {
        if (large.ReadByte() != 42 || large.Seek(-1, SeekOrigin.End) != (16 << 20) + 9 || large.ReadByte() != 23) throw new Exception("multipart");
    }
    Run("Delete", Path.GetDirectoryName(dest), true, true);
}
Console.WriteLine(app + " .NET SDK provider passed");

if (args[1] == "primary" && Environment.GetEnvironmentVariable("MEDIA_LARGE_TEST") == "1")
{
    var file = root + "/transfer.bin";
    var data = new byte[1 << 20];
    using (var output = (Stream)Run("Open", file, FileMode.Create))
    {
        for (int i = 0; i <= 1024; i++)
        {
            Array.Fill(data, (byte)(i % 251));
            output.Write(data, 0, i == 1024 ? 123 : data.Length);
        }
    }
    using var input = (Stream)Run("Open", file, FileMode.Open);
    for (int i = 0; i <= 1024; i++)
    {
        var n = i == 1024 ? 123 : data.Length;
        input.ReadExactly(data, 0, n);
        if (data.AsSpan(0, n).ContainsAnyExcept((byte)(i % 251))) throw new IOException("Corrupt data at MiB " + i);
    }
    if (input.ReadByte() != -1) throw new IOException("Trailing bytes");
    Console.WriteLine(app + " streamed 1 GiB + 123 bytes each way");
}
