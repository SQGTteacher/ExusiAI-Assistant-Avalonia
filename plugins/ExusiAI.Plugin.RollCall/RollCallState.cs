using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace ExusiAI.Plugin.RollCall;

public enum RollCallStatus { Pending, Called, Absent }

public sealed record RollCallStudent(string Name, string StudentId = "", string ClassName = "", RollCallStatus Status = RollCallStatus.Pending)
{
    /// <summary>不透明、持久化的行键，避免用可能重复的学号或姓名定位学生。</summary>
    public string Key { get; init; } = "";
}

public sealed record RollCallEvent(DateTimeOffset Time, string Name, string StudentId, RollCallStatus Status)
{
    public string StudentKey { get; init; } = "";

    /// <summary>旧档中身份歧义、无法唯一归属学生的事件。必须以空 StudentKey 原样保留并允许写回，绝不猜测归属。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool LegacyUnresolved { get; init; }
}

public sealed record RollCallSnapshot(IReadOnlyList<RollCallStudent> Students, IReadOnlyList<RollCallEvent> Events, string? CurrentStudentId = null)
{
    /// <summary>新版本按不透明键恢复当前学生；旧 JSON 没有该字段时仍按 CurrentStudentId 唯一匹配。</summary>
    public string? CurrentStudentKey { get; init; }

    /// <summary>存档格式版本；0/缺省为旧版裸快照，1 起带 ArchiveId 与单调修订号。</summary>
    public int SchemaVersion { get; init; }

    /// <summary>稳定存档标识：同一份点名记录在主目录与恢复副本间共享，不随每次保存变化。</summary>
    public string ArchiveId { get; init; } = "";

    /// <summary>单调修订号：每次基于当前存档提交新状态时递增；旧档缺省为 0。</summary>
    public long Revision { get; init; }
}

public sealed class RollCallSession
{
    private readonly List<RollCallStudent> students;
    private readonly List<RollCallEvent> events;

    public IReadOnlyList<RollCallStudent> Students => students;
    public IReadOnlyList<RollCallEvent> Events => events;
    public RollCallStudent? Current { get; private set; }
    public int RemainingCount => students.Count(student => student.Status == RollCallStatus.Pending);
    public bool CanMarkAbsent => Current?.Status == RollCallStatus.Called;
    public bool CanUndo => Current is not null;
    public bool HasRoundProgress => Current is not null || events.Count > 0 || students.Any(student => student.Status != RollCallStatus.Pending);

    public RollCallSession(IEnumerable<RosterEntry> roster) : this(new RollCallSnapshot(roster.Select(item => new RollCallStudent(item.Name, item.StudentId, item.ClassName)).ToArray(), [])) { }

    public RollCallSession(RollCallSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var rawStudents = snapshot.Students ?? throw new ArgumentException("存档缺少学生列表。", nameof(snapshot));
        var rawEvents = snapshot.Events ?? throw new ArgumentException("存档缺少事件列表。", nameof(snapshot));
        var usedKeys = new HashSet<string>(StringComparer.Ordinal);
        students = new List<RollCallStudent>(rawStudents.Count);
        foreach (var raw in rawStudents)
        {
            var student = raw ?? throw new ArgumentException("存档包含空的学生条目。", nameof(snapshot));
            if (string.IsNullOrWhiteSpace(student.Key))
            {
                string key;
                do { key = Guid.NewGuid().ToString("N"); } while (!usedKeys.Add(key));
                student = student with { Key = key };
            }
            else if (!usedKeys.Add(student.Key))
            {
                // 重复键无法判断事件和当前人属于哪一位；交给加载校验拒绝，不能在这里静默改号。
                throw new ArgumentException("存档包含重复的学生 Key。", nameof(snapshot));
            }
            students.Add(student);
        }

        events = rawEvents.Select(item => item ?? throw new ArgumentException("存档包含空的事件条目。", nameof(snapshot))).ToList();
        if (!string.IsNullOrWhiteSpace(snapshot.CurrentStudentKey))
        {
            Current = students.FirstOrDefault(student => string.Equals(student.Key, snapshot.CurrentStudentKey, StringComparison.Ordinal));
        }
        else if (!string.IsNullOrWhiteSpace(snapshot.CurrentStudentId))
        {
            // 旧快照只带学号/姓名。只有唯一匹配时才恢复当前学生，歧义时宁可无当前，不能猜错人。
            var legacyMatches = students.Where(student => LegacyIdentity(student) == snapshot.CurrentStudentId).ToArray();
            Current = legacyMatches.Length == 1 ? legacyMatches[0] : null;
        }
    }

    public RollCallStudent? DrawNext()
    {
        var pending = students.Select((student, index) => (student, index)).Where(item => item.student.Status == RollCallStatus.Pending).ToArray();
        if (pending.Length == 0) return null;
        var selected = pending[RandomNumberGenerator.GetInt32(pending.Length)];
        var updated = selected.student with { Status = RollCallStatus.Called };
        students[selected.index] = updated;
        Current = updated;
        events.Add(new(DateTimeOffset.Now, updated.Name, updated.StudentId, updated.Status) { StudentKey = updated.Key });
        return updated;
    }

    public void MarkCurrentAbsent() => TryMarkCurrentAbsent();

    public bool TryMarkCurrentAbsent()
    {
        if (Current is not { Status: RollCallStatus.Called } current) return false;
        var index = students.FindIndex(student => student.Key == current.Key);
        if (index < 0) return false;
        Current = students[index] with { Status = RollCallStatus.Absent };
        students[index] = Current;
        events.Add(new(DateTimeOffset.Now, Current.Name, Current.StudentId, Current.Status) { StudentKey = Current.Key });
        return true;
    }

    public void Undo() => TryUndo();

    public bool TryUndo()
    {
        if (Current is null) return false;
        var current = Current;
        var index = students.FindIndex(student => student.Key == current.Key);
        if (index < 0) return false;
        students[index] = students[index] with { Status = RollCallStatus.Pending };
        // 只撤销本次抽取在事件尾部留下的记录：Called，或 Called 后紧跟的 Absent。
        // 不按 Name/StudentId 批量删除：同名同号（或都无学号）的旧事件可能属于另一位学生，
        // 旧档缺键时也无法证明归属，宁可保留历史也不能误删。
        if (events.Count > 0 && !string.IsNullOrEmpty(current.Key))
        {
            var last = events[^1];
            if (string.Equals(last.StudentKey, current.Key, StringComparison.Ordinal))
            {
                var removeCount = 1;
                if (last.Status == RollCallStatus.Absent && events.Count >= 2)
                {
                    var previous = events[^2];
                    if (previous.Status == RollCallStatus.Called
                        && string.Equals(previous.StudentKey, current.Key, StringComparison.Ordinal))
                    {
                        removeCount = 2;
                    }
                }
                events.RemoveRange(events.Count - removeCount, removeCount);
            }
        }
        Current = null;
        return true;
    }

    public void ResetRound()
    {
        for (var index = 0; index < students.Count; index++) students[index] = students[index] with { Status = RollCallStatus.Pending };
        events.Clear();
        Current = null;
    }

    public RollCallSnapshot Snapshot() => new(students.ToArray(), events.ToArray(), Current is null ? null : LegacyIdentity(Current))
    {
        CurrentStudentKey = Current?.Key
    };

    private static string Identity(RollCallStudent student) => string.IsNullOrWhiteSpace(student.StudentId) ? student.Name : student.StudentId;
    internal static string LegacyIdentity(RollCallStudent student) => Identity(student);
}
