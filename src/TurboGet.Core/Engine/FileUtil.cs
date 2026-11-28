using TurboGet.Core.Models;

namespace TurboGet.Core.Engine;

public static class FileUtil
{
    private static readonly Dictionary<FileCategory, string[]> Extensions = new()
    {
        [FileCategory.Video] = new[] { ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".flv", ".webm", ".m4v", ".mpg", ".mpeg", ".3gp", ".ts", ".m3u8" },
        [FileCategory.Audio] = new[] { ".mp3", ".wav", ".flac", ".aac", ".ogg", ".m4a", ".wma", ".opus" },
        [FileCategory.Documents] = new[] { ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".txt", ".epub", ".csv", ".rtf", ".odt" },
        [FileCategory.Programs] = new[] { ".exe", ".msi", ".apk", ".dmg", ".deb", ".rpm", ".msix", ".appx", ".bat", ".iso" },
        [FileCategory.Archives] = new[] { ".zip", ".rar", ".7z", ".tar", ".gz", ".bz2", ".xz", ".tgz" },
        [FileCategory.Images] = new[] { ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".svg", ".ico", ".tiff" },
    };

    public static readonly Dictionary<FileCategory, string> FolderNames = new()
    {
        [FileCategory.Video] = "Video",
        [FileCategory.Audio] = "Music",
        [FileCategory.Documents] = "Documents",
        [FileCategory.Programs] = "Programs",
        [FileCategory.Archives] = "Compressed",
        [FileCategory.Images] = "Images",
        [FileCategory.Other] = "Other",
    };

    private static readonly Dictionary<string, string> MimeToExt = new(StringComparer.OrdinalIgnoreCase)
    {
        ["video/mp4"] = ".mp4", ["video/webm"] = ".webm", ["video/x-matroska"] = ".mkv", ["video/quicktime"] = ".mov",
        ["audio/mpeg"] = ".mp3", ["audio/mp4"] = ".m4a", ["audio/ogg"] = ".ogg", ["audio/wav"] = ".wav", ["audio/x-wav"] = ".wav",
        ["application/pdf"] = ".pdf", ["application/zip"] = ".zip", ["application/x-rar-compressed"] = ".rar",
        ["application/x-7z-compressed"] = ".7z", ["image/jpeg"] = ".jpg", ["image/png"] = ".png", ["image/gif"] = ".gif",
        ["image/webp"] = ".webp", ["application/vnd.apple.mpegurl"] = ".m3u8", ["application/x-mpegurl"] = ".m3u8",
    };

    public static FileCategory Categorize(string fileName)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        foreach (var (cat, exts) in Extensions)
            if (exts.Contains(ext)) return cat;
        return FileCategory.Other;
    }

    public static string? ExtensionForMime(string? mime)
    {
        if (string.IsNullOrWhiteSpace(mime)) return null;
        var m = mime.Split(';')[0].Trim();
        return MimeToExt.TryGetValue(m, out var e) ? e : null;
    }

    // Windows device names: "nul", "aux.txt", "con.tar.gz" all refer to devices, not files.
    private static readonly System.Text.RegularExpressions.Regex ReservedName = new(
        @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    public static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        var clean = new string(chars).Trim().TrimEnd('.', ' ');
        if (clean.Length > 180)
        {
            var ext = Path.GetExtension(clean);
            // A "extension" this long is just text after a dot (e.g. "v1.0-<long slug>"); keeping it
            // made the slice below negative and threw.
            if (ext.Length > 20) ext = "";
            clean = clean[..(180 - ext.Length)].TrimEnd('.', ' ') + ext;
        }
        if (string.IsNullOrWhiteSpace(clean)) return "download";
        if (ReservedName.IsMatch(clean.Split('.')[0].TrimEnd(' '))) clean = "_" + clean;
        return clean;
    }

    /// <summary>Returns a path in <paramref name="dir"/> that does not collide with an existing file or in-flight download.</summary>
    public static string UniqueName(string dir, string fileName, Func<string, bool>? isReserved = null)
    {
        var name = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        var candidate = fileName;
        for (var i = 1; File.Exists(Path.Combine(dir, candidate)) || File.Exists(Path.Combine(dir, candidate) + ".tgpart")
                        || (isReserved?.Invoke(Path.Combine(dir, candidate)) ?? false); i++)
            candidate = $"{name} ({i}){ext}";
        return candidate;
    }

    public static string FileNameFromUrl(string url)
    {
        try
        {
            var uri = new Uri(url);
            var last = Uri.UnescapeDataString(uri.Segments.LastOrDefault()?.Trim('/') ?? "");
            return string.IsNullOrWhiteSpace(last) ? uri.Host : SanitizeFileName(last);
        }
        catch { return "download"; }
    }

    public static string FormatSize(long bytes)
    {
        if (bytes < 0) return "—";
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes; var i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{v:0} {units[i]}" : $"{v:0.##} {units[i]}";
    }
}
