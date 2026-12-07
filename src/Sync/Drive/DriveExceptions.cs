namespace DocuLife.Sync.Drive;

public sealed class DriveTokenRevokedException : Exception
{
    public string? AccountEmail { get; }

    public DriveTokenRevokedException(string? accountEmail, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        AccountEmail = accountEmail;
    }
}

public sealed class DriveAdminBlockedException : Exception
{
    public string? OAuthClientId { get; }

    public DriveAdminBlockedException(string? oauthClientId, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        OAuthClientId = oauthClientId;
    }
}

public sealed class DriveOfflineException : Exception
{
    public DriveOfflineException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
