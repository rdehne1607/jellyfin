namespace MediaBrowser.Controller.Library;

/// <summary>Intended effect of a SCIM provisioning request.</summary>
public enum ScimOperation
{
    /// <summary>Calculate changes without persisting them.</summary>
    Preview,

    /// <summary>Create or update a managed account.</summary>
    Apply,

    /// <summary>Disable the account and remove the provisioning link, preserving local data.</summary>
    Deprovision
}
