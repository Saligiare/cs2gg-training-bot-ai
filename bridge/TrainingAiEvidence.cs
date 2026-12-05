using System.Text;

namespace CS2GGTrainingAim;

// The managed Tools launcher supplies a writable, game-owned directory.
// Keep important AI transitions available even when CSS has no file sink.
internal static class TrainingAiEvidence
{
    private const string Filename = "cs2gg-aim-runtime.log";
    private const int MaximumBytes = 256 * 1024;

    public static void Reset() => Store("aim.ai.evidence.started", reset: true);

    public static void Write(string message) => Store(message, reset: false);

    private static void Store(string message, bool reset)
    {
        var directory = Environment.GetEnvironmentVariable("CS2GG_TRAINING_AI_WRITE_PATH");
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory)) return;

        try
        {
            if (!Directory.Exists(directory) || File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)) return;
            var path = Path.Combine(directory, Filename);
            if (new FileInfo(path).LinkTarget is not null) return;
            var text = message[..Math.Min(message.Length, 1700)].Replace('\r', ' ').Replace('\n', ' ');
            var bytes = Encoding.UTF8.GetBytes($"{DateTimeOffset.UtcNow:O} pid={Environment.ProcessId} {text}\n");
            using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            if (reset) file.SetLength(0);
            else if (file.Length + bytes.Length > MaximumBytes) KeepRecentLines(file);
            file.Seek(0, SeekOrigin.End);
            file.Write(bytes);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void KeepRecentLines(FileStream file)
    {
        var recent = new byte[MaximumBytes / 2];
        file.Seek(-recent.Length, SeekOrigin.End);
        file.ReadExactly(recent);
        int firstNewline = Array.IndexOf(recent, (byte)'\n');
        file.SetLength(0);
        file.Position = 0;
        if (firstNewline >= 0) file.Write(recent.AsSpan(firstNewline + 1));
    }
}
