using System.IO;
using ExusiAI.Plugin.RollCall;
using System.IO.Compression;
using System.Text.Json;

namespace ExusiAI.Extension.Runtime.Tests;

public sealed class RollCallTests
{
    [Fact]
    public void ImporterRecognizesChineseCsvHeadersAndQuotedValues()
    {
        var result = RosterImporter.Parse("学号,姓名,班级\n01,张三,高一一班\n02,\"李,四\",高一一班");

        Assert.Collection(result,
            first => Assert.Equal(new RosterEntry("张三", "01", "高一一班"), first),
            second => Assert.Equal(new RosterEntry("李,四", "02", "高一一班"), second));
    }

    [Fact]
    public void ImporterAcceptsOneNamePerLineAndRemovesDuplicates()
    {
        var result = RosterImporter.Parse("张三\n李四\n张三\n");

        Assert.Equal(["张三", "李四"], result.Select(item => item.Name));
    }

    [Fact]
    public void SessionDrawsEveryStudentOnlyOncePerRound()
    {
        var session = new RollCallSession([new("甲"), new("乙"), new("丙")]);
        var names = Enumerable.Range(0, 3).Select(_ => session.DrawNext()!.Name).ToArray();

        Assert.Equal(3, names.Distinct().Count());
        Assert.Equal(0, session.RemainingCount);
        Assert.Null(session.DrawNext());
    }

    [Fact]
    public void UndoReturnsCurrentStudentToPool()
    {
        var session = new RollCallSession([new("甲")]);
        session.DrawNext();
        session.MarkCurrentAbsent();
        session.Undo();

        Assert.Equal(1, session.RemainingCount);
        Assert.Empty(session.Events);
        Assert.Null(session.Current);
    }

    [Fact]
    public async Task ImporterReadsFirstXlsxWorksheet()
    {
        var path = Path.Combine(AppContext.BaseDirectory, $"roster-{Guid.NewGuid():N}.xlsx");
        try
        {
            using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                Write(archive, "xl/workbook.xml", """<workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="名单" sheetId="1" r:id="rId1"/></sheets></workbook>""");
                Write(archive, "xl/_rels/workbook.xml.rels", """<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Target="worksheets/sheet1.xml" Type="worksheet"/></Relationships>""");
                Write(archive, "xl/sharedStrings.xml", """<sst xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><si><t>学号</t></si><si><t>姓名</t></si><si><t>班级</t></si><si><t>张三</t></si><si><t>高一一班</t></si></sst>""");
                Write(archive, "xl/worksheets/sheet1.xml", """<worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData><row r="1"><c r="A1" t="s"><v>0</v></c><c r="B1" t="s"><v>1</v></c><c r="C1" t="s"><v>2</v></c></row><row r="2"><c r="A2"><v>01</v></c><c r="B2" t="s"><v>3</v></c><c r="C2" t="s"><v>4</v></c></row></sheetData></worksheet>""");
            }

            var result = await RosterImporter.ParseFileAsync(path);
            Assert.Equal(new RosterEntry("张三", "01", "高一一班"), Assert.Single(result));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void MarkAbsentIsIdempotentAndOnlyAvailableAfterDraw()
    {
        var session = new RollCallSession([new("甲")]);
        Assert.False(session.CanMarkAbsent);
        Assert.False(session.TryMarkCurrentAbsent());
        session.DrawNext();
        Assert.True(session.CanMarkAbsent);
        Assert.True(session.TryMarkCurrentAbsent());
        Assert.False(session.CanMarkAbsent);
        var eventCount = session.Events.Count;
        Assert.False(session.TryMarkCurrentAbsent());
        Assert.Equal(eventCount, session.Events.Count);
        Assert.Equal(RollCallStatus.Absent, session.Students.Single().Status);
    }

    [Fact]
    public void UndoOnlyTargetsCurrentAndNeverClaimsOlderHistoryWasUndone()
    {
        var session = new RollCallSession([new("甲"), new("乙")]);
        var first = session.DrawNext()!;
        var second = session.DrawNext()!;
        Assert.True(session.CanUndo);
        Assert.True(session.TryUndo());
        Assert.Equal(RollCallStatus.Pending, session.Students.Single(student => student.Key == second.Key).Status);
        Assert.Equal(RollCallStatus.Called, session.Students.Single(student => student.Key == first.Key).Status);
        Assert.Null(session.Current);
        Assert.False(session.CanUndo);
        Assert.False(session.TryUndo());
        Assert.Single(session.Events);
        Assert.Equal(first.Name, session.Events[0].Name);
    }

    [Fact]
    public void KeysStayStableAcrossStatusChangesUndoAndSaveRoundTrip()
    {
        var session = new RollCallSession([new("甲", "01", "一班"), new("乙", "02", "一班")]);
        Assert.NotEmpty(session.Students.Select(student => student.Key));
        Assert.Equal(2, session.Students.Select(student => student.Key).Distinct().Count());
        var chosen = session.DrawNext()!;
        Assert.Equal(chosen.Key, session.Current!.Key);
        session.MarkCurrentAbsent();
        Assert.Equal(chosen.Key, session.Current!.Key);
        var saved = JsonSerializer.Serialize(session.Snapshot());
        var reloaded = new RollCallSession(JsonSerializer.Deserialize<RollCallSnapshot>(saved)!);
        Assert.Equal(chosen.Key, reloaded.Current!.Key);
        Assert.Equal(RollCallStatus.Absent, reloaded.Current.Status);
        Assert.True(reloaded.TryUndo());
        Assert.Equal(RollCallStatus.Pending, reloaded.Students.Single(student => student.Key == chosen.Key).Status);
    }

    [Fact]
    public void LegacySnapshotWithoutKeysRestoresUniqueCurrentAndWritesAdditiveKeyFields()
    {
        const string legacy = """{"Students":[{"Name":"张三","StudentId":"01","ClassName":"一班","Status":1}],"Events":[],"CurrentStudentId":"01"}""";
        var snapshot = JsonSerializer.Deserialize<RollCallSnapshot>(legacy)!;
        Assert.Equal(RollCallStatus.Called, snapshot.Students[0].Status);
        var session = new RollCallSession(snapshot);
        Assert.Equal("张三", session.Current?.Name);
        Assert.NotEmpty(session.Current!.Key);
        var json = JsonSerializer.Serialize(session.Snapshot());
        Assert.Contains("\"Key\"", json);
        Assert.Contains("\"CurrentStudentKey\"", json);
        Assert.Contains("\"CurrentStudentId\"", json);
    }

    [Fact]
    public void AmbiguousLegacyCurrentIsClearedRatherThanGuessingFirstDuplicateId()
    {
        var students = new[]
        {
            new RollCallStudent("张三", "01", "一班", RollCallStatus.Called),
            new RollCallStudent("李四", "01", "二班", RollCallStatus.Pending)
        };
        var session = new RollCallSession(new RollCallSnapshot(students, [], "01"));
        Assert.Null(session.Current);
        Assert.False(session.CanUndo);
        Assert.False(session.CanMarkAbsent);
    }

    [Fact]
    public void DuplicateStudentIdsUseStableKeyInsteadOfMarkingTheFirstMatch()
    {
        var original = new RollCallSession([new("张三", "01", "一班"), new("李四", "01", "二班")]);
        var second = original.Students[1];
        var students = new[] { original.Students[0], second with { Status = RollCallStatus.Called } };
        var snapshot = new RollCallSnapshot(students, [], "01") { CurrentStudentKey = second.Key };
        var session = new RollCallSession(snapshot);
        Assert.Equal("李四", session.Current?.Name);
        Assert.True(session.TryMarkCurrentAbsent());
        Assert.Equal(RollCallStatus.Pending, session.Students[0].Status);
        Assert.Equal(RollCallStatus.Absent, session.Students[1].Status);
        Assert.Equal("李四", session.Events.Single().Name);
    }

    [Fact]
    public void ResetClearsRoundButKeepsRosterAndItsKeys()
    {
        var session = new RollCallSession([new("甲", "01", "一班"), new("乙", "02", "二班")]);
        var keys = session.Students.Select(student => student.Key).ToArray();
        session.DrawNext();
        session.MarkCurrentAbsent();
        session.ResetRound();
        Assert.Equal(keys, session.Students.Select(student => student.Key).ToArray());
        Assert.All(session.Students, student => Assert.Equal(RollCallStatus.Pending, student.Status));
        Assert.Empty(session.Events);
        Assert.Null(session.Current);
        Assert.Equal(2, session.RemainingCount);
    }

    [Fact]
    public void UndoAfterAbsentRemovesOnlyCurrentTurnTailEvents()
    {
        var session = new RollCallSession([new("甲", "01"), new("乙", "02")]);
        var first = session.DrawNext()!;
        session.MarkCurrentAbsent();
        var second = session.DrawNext()!;
        session.MarkCurrentAbsent();
        Assert.NotEqual(first.Key, second.Key);
        Assert.Equal(4, session.Events.Count);

        Assert.True(session.TryUndo());

        Assert.Equal(2, session.Events.Count);
        Assert.All(session.Events, item => Assert.Equal(first.Key, item.StudentKey));
        Assert.Equal(RollCallStatus.Absent, session.Students.Single(student => student.Key == first.Key).Status);
        Assert.Equal(RollCallStatus.Pending, session.Students.Single(student => student.Key == second.Key).Status);
        Assert.Null(session.Current);
    }

    [Fact]
    public void UndoNeverDeletesAnotherStudentEventsByMatchingNameAndStudentId()
    {
        var first = new RollCallStudent("张三", "01", "一班", RollCallStatus.Called) { Key = "k1" };
        var second = new RollCallStudent("张三", "01", "二班", RollCallStatus.Called) { Key = "k2" };
        var events = new[]
        {
            // 旧档缺键的歧义事件无法证明属于谁，必须保留。
            new RollCallEvent(DateTimeOffset.Now, "张三", "01", RollCallStatus.Called) { StudentKey = "" },
            // 尾部事件明确属于另一位同名同号学生，撤销当前学生不能按姓名+学号删它。
            new RollCallEvent(DateTimeOffset.Now, "张三", "01", RollCallStatus.Called) { StudentKey = "k2" },
        };
        var session = new RollCallSession(new RollCallSnapshot([first, second], events, "01") { CurrentStudentKey = "k1" });

        Assert.True(session.TryUndo());

        Assert.Equal(2, session.Events.Count);
        Assert.Equal(RollCallStatus.Pending, session.Students.Single(student => student.Key == "k1").Status);
        Assert.Equal(RollCallStatus.Called, session.Students.Single(student => student.Key == "k2").Status);
    }

    [Fact]
    public void UndoDoesNotRemoveOlderEventsOfTheSameStudentOutsideTheTailTurn()
    {
        var first = new RollCallStudent("甲", "01", "一班", RollCallStatus.Called) { Key = "k1" };
        var second = new RollCallStudent("乙", "02", "一班", RollCallStatus.Called) { Key = "k2" };
        var events = new[]
        {
            new RollCallEvent(DateTimeOffset.Now, "甲", "01", RollCallStatus.Called) { StudentKey = "k1" },
            new RollCallEvent(DateTimeOffset.Now, "乙", "02", RollCallStatus.Called) { StudentKey = "k2" },
            new RollCallEvent(DateTimeOffset.Now, "甲", "01", RollCallStatus.Called) { StudentKey = "k1" },
        };
        var session = new RollCallSession(new RollCallSnapshot([first, second], events, "01") { CurrentStudentKey = "k1" });

        Assert.True(session.TryUndo());

        Assert.Equal(2, session.Events.Count);
        Assert.Equal(["k1", "k2"], session.Events.Select(item => item.StudentKey));
        Assert.Equal(RollCallStatus.Pending, session.Students.Single(student => student.Key == "k1").Status);
        Assert.Equal(RollCallStatus.Called, session.Students.Single(student => student.Key == "k2").Status);
    }
    private static void Write(ZipArchive archive, string path, string content)
    {
        using var writer = new StreamWriter(archive.CreateEntry(path).Open());
        writer.Write(content);
    }
}
