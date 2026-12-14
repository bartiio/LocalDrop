namespace BetterLocalSend.Core.Storage;

/// <summary>
/// Resolves filename collisions using the <c>name (1).ext</c>, <c>name (2).ext</c> convention.
/// </summary>
public static class FileCollisionResolver
{
    public static string Resolve(string targetPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);

        if (!File.Exists(targetPath))
        {
            return targetPath;
        }

        string dir = Path.GetDirectoryName(targetPath) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(targetPath);
        string ext = Path.GetExtension(targetPath);

        for (int i = 1; ; i++)
        {
            string candidateName = string.IsNullOrEmpty(ext)
                ? $"{stem} ({i})"
                : $"{stem} ({i}){ext}";
            string candidatePath = string.IsNullOrEmpty(dir)
                ? candidateName
                : Path.Combine(dir, candidateName);

            if (!File.Exists(candidatePath))
            {
                return candidatePath;
            }
        }
    }
}
