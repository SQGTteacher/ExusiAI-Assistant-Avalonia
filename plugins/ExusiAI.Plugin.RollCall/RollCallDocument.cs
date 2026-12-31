namespace ExusiAI.Plugin.RollCall;

/// <summary>点名存档格式版本、文件名约定与加载校验/迁移规则。</summary>
internal static class RollCallDocumentFormat
{
    internal const int CurrentSchemaVersion = 1;
    internal const string FileName = "session.json";
    internal const string LockedTempSuffix = ".tmp";
    internal const string PreviousPrefix = "session.previous-";
    internal const string UnselectedPrefix = "session.unselected-";
    internal const int MaxArchivedStudents = 200_000;
    internal const int MaxArchivedEvents = 500_000;
    internal const int MaxKeyLength = 128;
    internal const int MaxArchiveIdLength = 128;
}

internal sealed record RollCallValidationResult(RollCallSnapshot? Snapshot, string? Problem)
{
    public bool IsValid => Snapshot is not null && Problem is null;
    public bool IsLegacy => IsValid && Snapshot!.SchemaVersion == 0;

    internal static RollCallValidationResult Invalid(string problem) => new(null, problem);
    internal static RollCallValidationResult Valid(RollCallSnapshot snapshot) => new(snapshot, null);
}

/// <summary>
/// 反序列化后的唯一入口：先验证结构/状态/键/当前人关联，再做旧档键迁移。
/// 任何一项不合法都不能进入会话或写回磁盘。
/// </summary>
internal static class RollCallDocumentValidator
{
    internal static RollCallValidationResult ValidateAndMigrate(RollCallSnapshot? raw)
    {
        if (raw is null) return RollCallValidationResult.Invalid("存档内容为空");
        var schema = raw.SchemaVersion;
        if (schema < 0 || schema > RollCallDocumentFormat.CurrentSchemaVersion)
            return RollCallValidationResult.Invalid("不支持的存档版本");
        var isLegacy = schema == 0;
        var archiveId = raw.ArchiveId ?? string.Empty;
        var revision = raw.Revision;
        if (isLegacy)
        {
            // 旧档/过渡版本（带 Key 但无存档元数据）一律视为来源未归属的 legacy 档。
            archiveId = string.Empty;
            revision = 0;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(archiveId) || archiveId.Length > RollCallDocumentFormat.MaxArchiveIdLength)
                return RollCallValidationResult.Invalid("存档缺少稳定的存档标识");
            if (revision <= 0) return RollCallValidationResult.Invalid("存档修订号无效");
        }

        var rawStudents = raw.Students;
        var rawEvents = raw.Events;
        if (rawStudents is null) return RollCallValidationResult.Invalid("存档缺少学生列表");
        if (rawEvents is null) return RollCallValidationResult.Invalid("存档缺少事件列表");
        if (rawStudents.Count > RollCallDocumentFormat.MaxArchivedStudents) return RollCallValidationResult.Invalid("学生数量超出可处理范围");
        if (rawEvents.Count > RollCallDocumentFormat.MaxArchivedEvents) return RollCallValidationResult.Invalid("事件数量超出可处理范围");

        var usedKeys = new HashSet<string>(StringComparer.Ordinal);
        var students = new List<RollCallStudent>(rawStudents.Count);
        foreach (var rawStudent in rawStudents)
        {
            if (rawStudent is null) return RollCallValidationResult.Invalid("学生列表包含空条目");
            if (string.IsNullOrWhiteSpace(rawStudent.Name)) return RollCallValidationResult.Invalid("学生姓名缺失");
            if (rawStudent.Status is not (RollCallStatus.Pending or RollCallStatus.Called or RollCallStatus.Absent))
                return RollCallValidationResult.Invalid("学生状态值无效");
            var key = rawStudent.Key ?? string.Empty;
            if (string.IsNullOrWhiteSpace(key))
            {
                if (!isLegacy) return RollCallValidationResult.Invalid("学生缺少行键");
                do { key = Guid.NewGuid().ToString("N"); } while (!usedKeys.Add(key));
                students.Add(rawStudent with { Key = key, StudentId = rawStudent.StudentId ?? string.Empty, ClassName = rawStudent.ClassName ?? string.Empty });
            }
            else
            {
                if (key.Length > RollCallDocumentFormat.MaxKeyLength) return RollCallValidationResult.Invalid("学生行键过长");
                if (!usedKeys.Add(key)) return RollCallValidationResult.Invalid("学生行键重复");
                students.Add(rawStudent with { StudentId = rawStudent.StudentId ?? string.Empty, ClassName = rawStudent.ClassName ?? string.Empty });
            }
        }

        // 旧事件缺键时只在“姓名+学号”唯一对应一名学生时迁移归属，歧义保留空键，不猜。
        var identityMatches = new Dictionary<(string Name, string StudentId), (int Count, string Key)>();
        foreach (var student in students)
        {
            var identity = (student.Name, student.StudentId);
            if (identityMatches.TryGetValue(identity, out var existing))
            {
                identityMatches[identity] = (existing.Count + 1, existing.Key);
            }
            else
            {
                identityMatches[identity] = (1, student.Key);
            }
        }

        var events = new List<RollCallEvent>(rawEvents.Count);
        foreach (var rawEvent in rawEvents)
        {
            if (rawEvent is null) return RollCallValidationResult.Invalid("事件列表包含空条目");
            if (string.IsNullOrWhiteSpace(rawEvent.Name)) return RollCallValidationResult.Invalid("事件姓名缺失");
            if (rawEvent.Status is not (RollCallStatus.Called or RollCallStatus.Absent))
                return RollCallValidationResult.Invalid("事件状态值无效");
            var studentId = rawEvent.StudentId ?? string.Empty;
            var eventName = rawEvent.Name;
            var studentKey = rawEvent.StudentKey ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(studentKey) && !usedKeys.Contains(studentKey))
            {
                if (!isLegacy) return RollCallValidationResult.Invalid("事件引用了不存在的学生键");
                studentKey = string.Empty;
            }
            var legacyUnresolved = false;
            if (string.IsNullOrWhiteSpace(studentKey))
            {
                if (isLegacy)
                {
                    if (identityMatches.TryGetValue((eventName, studentId), out var match) && match.Count == 1)
                    {
                        studentKey = match.Key;
                    }
                    else
                    {
                        // 旧档身份歧义的历史事件保留为空键并显式标记，升级后仍可原样写回、重载与继续抽取。
                        legacyUnresolved = true;
                    }
                }
                else if (rawEvent.LegacyUnresolved)
                {
                    legacyUnresolved = true;
                }
                else
                {
                    return RollCallValidationResult.Invalid("事件缺少学生键");
                }
            }
            else if (!isLegacy && rawEvent.LegacyUnresolved)
            {
                return RollCallValidationResult.Invalid("旧档未归属标记不能附加到已有学生键的事件");
            }
            events.Add(rawEvent with { Name = eventName, StudentId = studentId, StudentKey = studentKey, LegacyUnresolved = legacyUnresolved });
        }

        RollCallStudent? current = null;
        var currentKey = raw.CurrentStudentKey ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(currentKey))
        {
            var match = students.FirstOrDefault(student => string.Equals(student.Key, currentKey, StringComparison.Ordinal));
            if (match is not null)
            {
                current = match;
            }
            else if (!isLegacy)
            {
                return RollCallValidationResult.Invalid("当前学生键不存在");
            }
        }
        if (current is null && raw.CurrentStudentId is not null && !string.IsNullOrWhiteSpace(raw.CurrentStudentId))
        {
            if (!isLegacy && string.IsNullOrWhiteSpace(currentKey))
                return RollCallValidationResult.Invalid("当前学生缺少当前学生键");
            if (isLegacy)
            {
                var matches = students.Where(student => RollCallSession.LegacyIdentity(student) == raw.CurrentStudentId).ToArray();
                if (matches.Length == 1) current = matches[0];
            }
        }
        if (current is not null && current.Status == RollCallStatus.Pending)
            return RollCallValidationResult.Invalid("当前学生状态无效");

        var normalized = new RollCallSnapshot(
            students.ToArray(),
            events.ToArray(),
            current is null ? null : RollCallSession.LegacyIdentity(current))
        {
            CurrentStudentKey = current?.Key,
            SchemaVersion = schema,
            ArchiveId = archiveId,
            Revision = revision,
        };
        return RollCallValidationResult.Valid(normalized);
    }

    /// <summary>写入前检查：必须是当前格式且带有效存档标识与正修订号。旧档不直接覆盖写。</summary>
    internal static string? ValidateForSave(RollCallSnapshot snapshot)
    {
        if (snapshot.SchemaVersion != RollCallDocumentFormat.CurrentSchemaVersion) return "点名存档缺少格式版本";
        if (string.IsNullOrWhiteSpace(snapshot.ArchiveId) || snapshot.ArchiveId.Length > RollCallDocumentFormat.MaxArchiveIdLength)
            return "点名存档缺少稳定的存档标识";
        if (snapshot.Revision <= 0) return "点名存档修订号无效";
        var checkedSnapshot = ValidateAndMigrate(snapshot);
        if (!checkedSnapshot.IsValid) return checkedSnapshot.Problem;
        if (!string.Equals(checkedSnapshot.Snapshot!.ArchiveId, snapshot.ArchiveId, StringComparison.Ordinal)
            || checkedSnapshot.Snapshot.Revision != snapshot.Revision)
            return "点名存档元数据无效";
        return null;
    }
}
