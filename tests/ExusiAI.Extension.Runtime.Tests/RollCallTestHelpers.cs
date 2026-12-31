using System.Text.Json;
using ExusiAI.Plugin.RollCall;

namespace ExusiAI.Extension.Runtime.Tests;

internal static class RollCallTestData
{
    public static RollCallSnapshot Document(RollCallSession session, string archiveId = "archive-a", long revision = 1) =>
        session.Snapshot() with { SchemaVersion = 1, ArchiveId = archiveId, Revision = revision };

    public static RollCallSnapshot Document(IEnumerable<RosterEntry> roster, string archiveId = "archive-a", long revision = 1) =>
        Document(new RollCallSession(roster), archiveId, revision);

    public static string Json(RollCallSnapshot snapshot) => JsonSerializer.Serialize(snapshot);

    public static async Task WriteAsync(string directory, RollCallSnapshot snapshot)
    {
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "session.json"), Json(snapshot));
    }

    public static async Task WriteTextAsync(string directory, string content)
    {
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "session.json"), content);
    }

    public static string NewRoot(string prefix)
    {
        var root = Path.Combine(AppContext.BaseDirectory, prefix + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    public static void DeleteRoot(string root)
    {
        try
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
