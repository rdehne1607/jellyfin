#nullable disable

#pragma warning disable CS1591

using System;

namespace MediaBrowser.Controller.Session
{
    public class AuthenticationRequest
    {
        /// <summary>Gets or sets a value indicating whether this request must reject elevated sessions.</summary>
        public bool ClientOnly { get; set; }

        public string Username { get; set; }

        public Guid UserId { get; set; }

        public string Password { get; set; }

        [Obsolete("Send full password in Password field")]
        public string PasswordSha1 { get; set; }

        public string App { get; set; }

        public string AppVersion { get; set; }

        public string DeviceId { get; set; }

        public string DeviceName { get; set; }

        public string RemoteEndPoint { get; set; }
    }
}
