using System.Text;

namespace Files.Api.Files;

// Blob names are built on the server as "{id}/{safe-name}". The client's file name is
// never used as a path, so "../" or a name that collides with another upload is harmless.
public static class BlobNames
{
    private const int MaxSafeNameLength = 100;

    public static string Create(Guid id, string fileName) => $"{id:N}/{SafeName(fileName)}";

    public static string Prefix(Guid id) => $"{id:N}/";

    public static bool TryGetId(string blobName, out Guid id)
    {
        var slash = blobName.IndexOf('/');
        id = Guid.Empty;
        return slash > 0 && Guid.TryParseExact(blobName[..slash], "N", out id);
    }

    private static string SafeName(string fileName)
    {
        var name = Path.GetFileName(fileName);
        var builder = new StringBuilder(Math.Min(name.Length, MaxSafeNameLength));
        foreach (var c in name)
        {
            if (builder.Length == MaxSafeNameLength) break;
            builder.Append(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '-');
        }

        var safe = builder.ToString().Trim('.', '-');
        return safe.Length > 0 ? safe : "file";
    }
}
