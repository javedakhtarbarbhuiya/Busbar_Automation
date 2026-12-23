namespace BusbarCursorTrackingSample.Services;

/// <summary>File names (part numbers) and the folder of the busbar parts the app creates.</summary>
internal static class PartFile
{
    private const int MaximumPartNoLength = 80;

    private static readonly string FolderFile = Path.Combine(
        System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
        "BusbarCursorTrackingSample", "save-folder.txt");

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>Why a part number cannot be a file name, or null when it can.</summary>
    public static string? Problem(string partNo)
    {
        if (partNo.Length > MaximumPartNoLength)
        {
            return $"The Part No. is too long (at most {MaximumPartNoLength} characters).";
        }

        if (partNo.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return "The Part No. is also the file name, so it cannot contain \\ / : * ? \" < > |";
        }

        return partNo.EndsWith('.') || ReservedNames.Contains(partNo.Split('.')[0].TrimEnd())
            ? $"Windows does not allow a file called {partNo}. Use another Part No."
            : null;
    }

    public static string? LoadFolder()
    {
        try
        {
            var folder = File.Exists(FolderFile) ? File.ReadAllText(FolderFile).Trim() : "";
            return folder.Length > 0 ? folder : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static void StoreFolder(string? folder)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FolderFile)!);
            File.WriteAllText(FolderFile, folder ?? "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not remembered this time; it still applies to this run.
        }
    }
}
