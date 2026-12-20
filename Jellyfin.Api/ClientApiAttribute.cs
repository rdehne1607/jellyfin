using System;

namespace Jellyfin.Api;

/// <summary>
/// Marks a reviewed client endpoint. Does not grant authorization or bypass existing policies.
/// </summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class ClientApiAttribute : Attribute
{
    /// <summary>Gets or sets a value indicating whether the endpoint is safe before initial setup.</summary>
    public bool AllowDuringSetup { get; set; }
}
