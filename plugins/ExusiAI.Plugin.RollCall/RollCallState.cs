using System.Security.Cryptography;
using System.Text.Json;
using System.IO;

namespace ExusiAI.Plugin.RollCall;

public enum RollCallStatus { Pending, Called, Absent }

public sealed record RollCallStudent(string Name, string StudentId = "", string ClassName = "", RollCallStatus Status = RollCallStatus.Pending);
public sealed record RollCallEvent(DateTimeOffset Time, string Name, string StudentId, RollCallStatus Status);
public sealed record RollCallSnapshot(IReadOnlyList<RollCallStudent> Students, IReadOnlyList<RollCallEvent> Events, string? CurrentStudentId = null);

public sealed class RollCallSession
{
    private readonly List<RollCallStudent> students;
    private readonly List<RollCallEvent> events;
    public IReadOnlyList<RollCallStudent> Students => students;
    public IReadOnlyList<RollCallEvent> Events => events;
    public RollCallStudent? Current { get; private set; }
    public int RemainingCount => students.Count(student => student.Status == RollCallStatus.Pending);

    public RollCallSession(IEnumerable<RosterEntry> roster) : this(new RollCallSnapshot(roster.Select(item => new RollCallStudent(item.Name, item.StudentId, item.ClassName)).ToArray(), [])) { }

    public RollCallSession(RollCallSnapshot snapshot)
    {
        students = snapshot.Students.ToList();
        events = snapshot.Events.ToList();
        Current = students.FirstOrDefault(student => Identity(student) == snapshot.CurrentStudentId);
    }

    public RollCallStudent? DrawNext()
    {
        var pending = students.Select((student, index) => (student, index)).Where(item => item.student.Status == RollCallStatus.Pending).ToArray();
        if (pending.Length == 0) return null;
        var selected = pending[RandomNumberGenerator.GetInt32(pending.Length)];
        var updated = selected.student with { Status = RollCallStatus.Called };
        students[selected.index] = updated;
        Current = updated;
        events.Add(new(DateTimeOffset.Now, updated.Name, updated.StudentId, updated.Status));
        return updated;
    }

    public void MarkCurrentAbsent()
    {
        if (Current is null) return;
        var index = students.FindIndex(student => Identity(student) == Identity(Current));
        if (index < 0) return;
        Current = students[index] with { Status = RollCallStatus.Absent };
        students[index] = Current;
        events.Add(new(DateTimeOffset.Now, Current.Name, Current.StudentId, Current.Status));
    }

    public void Undo()
    {
        if (Current is null) return;
        var index = students.FindIndex(student => Identity(student) == Identity(Current));
        if (index >= 0) students[index] = students[index] with { Status = RollCallStatus.Pending };
        events.RemoveAll(item => item.Name == Current.Name && item.StudentId == Current.StudentId);
        Current = null;
    }

    public void ResetRound()
    {
        for (var index = 0; index < students.Count; index++) students[index] = students[index] with { Status = RollCallStatus.Pending };
        events.Clear();
        Current = null;
    }

    public RollCallSnapshot Snapshot() => new(students.ToArray(), events.ToArray(), Current is null ? null : Identity(Current));
    private static string Identity(RollCallStudent student) => string.IsNullOrWhiteSpace(student.StudentId) ? student.Name : student.StudentId;
}

internal static class RollCallStore
{
    private const string PackageDataName = "exusiai.roll-call";

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    /// <summary>
    /// 名单落在 ExusiAI 自己的插件数据目录；受限环境（沙箱、受控文件夹）下该目录不可写时
    /// 退化到临时目录，保证点名仍能进行，只是重启后名单可能丢失。
    /// 必须与宿主 AppPaths 共用 EXUSIAI_DATA_ROOT 覆盖约定：设置了隔离数据根时
    /// 读、写都不得落到真实用户的 %LOCALAPPDATA% 目录。
    /// </summary>
    private static string[] Directories => ResolveDirectories(
        Environment.GetEnvironmentVariable("EXUSIAI_DATA_ROOT"),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Path.GetTempPath());

    internal static string[] ResolveDirectories(string? dataRootOverride, string? localApplicationData, string? tempDirectory)
    {
        if (!string.IsNullOrWhiteSpace(dataRootOverride))
        {
            var root = Path.GetFullPath(dataRootOverride);
            return new[]
            {
                Path.Combine(root, "plugin-data", PackageDataName),
                Path.Combine(root, "temp", PackageDataName)
            };
        }

        var local = string.IsNullOrWhiteSpace(localApplicationData)
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : localApplicationData;
        var temp = string.IsNullOrWhiteSpace(tempDirectory) ? Path.GetTempPath() : tempDirectory;
        return new[]
        {
            Path.Combine(local, "ExusiAI", "plugin-data", PackageDataName),
            Path.Combine(temp, "ExusiAI", PackageDataName)
        };
    }

    public static async Task<RollCallSnapshot?> LoadAsync()
    {
        foreach (var directory in Directories)
        {
            var path = Path.Combine(directory, "session.json");
            try
            {
                if (!File.Exists(path)) continue;
                await using var stream = File.OpenRead(path);
                return await JsonSerializer.DeserializeAsync<RollCallSnapshot>(stream, Options).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
            }
        }

        return null;
    }

    public static async Task<bool> TrySaveAsync(RollCallSnapshot snapshot)
    {
        foreach (var directory in Directories)
        {
            try
            {
                Directory.CreateDirectory(directory);
                var path = Path.Combine(directory, "session.json");
                var temporary = path + ".tmp";
                await using (var stream = File.Create(temporary))
                {
                    await JsonSerializer.SerializeAsync(stream, snapshot, Options).ConfigureAwait(false);
                }

                File.Move(temporary, path, true);
                return true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
            }
        }

        return false;
    }
}
