using System;

namespace MediaBrowser.Controller.Library;

/// <summary>A SCIM identifier or requested username is already in use.</summary>
public sealed class ScimConflictException : InvalidOperationException
{
    /// <summary>Initializes a new instance of the <see cref="ScimConflictException"/> class.</summary>
    public ScimConflictException()
        : base("Username or directory identifier already assigned.")
    {
    }
}
