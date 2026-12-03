namespace LanDeviceBridge.Host;

public sealed record ChatAttachment(string Name, int Length, string? ImageType);
public sealed record ChatAttachmentUpload(string Name, byte[] Content);
public sealed record ChatAttachmentPolicy(IReadOnlyList<string> Extensions, int MaxFiles, int MaxFileBytes, int MaxTotalBytes);

public static class ChatFiles
{
    public const int MaxFileBytes = 12 * 1024 * 1024;
    public const int MaxTotalBytes = 24 * 1024 * 1024;
    public const int MaxFiles = 8;

    public static ChatAttachmentPolicy Policy { get; } = new(Array.AsReadOnly(new[]
    {
        ".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp", ".heic", ".tif", ".tiff",
        ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".odt", ".ods", ".odp",
        ".rtf", ".txt", ".md", ".csv", ".tsv", ".json", ".log",
        ".mp3", ".m4a", ".aac", ".wav", ".flac", ".ogg", ".opus",
        ".mp4", ".mov", ".mkv", ".webm", ".avi",
        ".zip", ".7z", ".rar", ".tar", ".gz"
    }), MaxFiles, MaxFileBytes, MaxTotalBytes);

    public static string ValidateName(string name)
    {
        if (name.Length is 0 or > 128 || name != name.Trim() ||
            name.IndexOfAny(['<', '>', ':', '"', '/', '\\', '|', '?', '*']) >= 0 ||
            name.Any(char.IsControl) || !Policy.Extensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase))
            throw new ChatProblem(400, "请选择支持的图片、文档、音视频或压缩包，文件名最多 128 字。");
        var stem = name.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" ||
            (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && "0123456789¹²³".Contains(stem[3])))
            throw new ChatProblem(400, "请先给附件改一个普通文件名。");
        return name;
    }

    public static void ValidateLimits(int count, long largest, long total)
    {
        if (count > MaxFiles || largest > MaxFileBytes || total > MaxTotalBytes)
            throw new ChatProblem(413, "每条消息最多 8 个附件，单个不超过 12 MB，合计不超过 24 MB。");
    }
}
