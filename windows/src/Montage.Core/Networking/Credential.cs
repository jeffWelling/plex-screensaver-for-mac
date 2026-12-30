namespace Montage.Core.Networking;

public static class Credential
{
    /// <summary>Quoted header values must not contain separators or control characters.</summary>
    public static string Validate(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Any(c => c < '!' || c > '~' || c == '"' || c == '\\'))
            throw new MediaNetworkException(MediaNetworkError.InvalidCredential);
        return value;
    }
}
