using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace Montage.Core.Models;

/// <summary>The folder chosen for local artwork.</summary>
public sealed record LocalFolderReference(string Path)
{
    [JsonIgnore]
    public string DisplayName
    {
        get
        {
            var trimmed = System.IO.Path.TrimEndingDirectorySeparator(Path);
            var name = System.IO.Path.GetFileName(trimmed);
            return name.Length == 0 ? trimmed : name; // a drive root has no file name
        }
    }

    /// <summary>SHA-256 of the full path; names the folder's cache without storing the path there.</summary>
    [JsonIgnore]
    public string Identity
    {
        get
        {
            var full = Path.Length == 0 ? "" : System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(Path));
            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(full)));
        }
    }
}
