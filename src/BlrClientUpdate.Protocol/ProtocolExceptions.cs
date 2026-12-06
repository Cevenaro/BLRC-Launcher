namespace BlrClientUpdate.Protocol;

/// <summary>
/// Thrown when a client release manifest or signed envelope fails structural, pin, allowlist, or cryptographic validation.
/// </summary>
public class ManifestVerificationException : Exception
{
    public ManifestVerificationException(string message)
        : base(message)
    {
    }

    public ManifestVerificationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Thrown when an Ed25519 key file, public key, or manifest signature is invalid or untrusted.
/// </summary>
public sealed class SignatureVerificationException : ManifestVerificationException
{
    public SignatureVerificationException(string message)
        : base(message)
    {
    }

    public SignatureVerificationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Thrown when a relative or destination path violates client allowlist, traversal, or symlink rules.
/// </summary>
public sealed class AllowlistViolationException : ManifestVerificationException
{
    public AllowlistViolationException(string message)
        : base(message)
    {
    }

    public AllowlistViolationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Thrown when locating or verifying stock v1.40 <c>BLR.exe</c> fails.
/// </summary>
public sealed class StockExeException : Exception
{
    public StockExeException(string message)
        : base(message)
    {
    }

    public StockExeException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
