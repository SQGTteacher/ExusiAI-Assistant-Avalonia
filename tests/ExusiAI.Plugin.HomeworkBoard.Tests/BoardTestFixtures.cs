using ExusiAI.Extension.Abstractions;
using ExusiAI.Plugin.HomeworkBoard.Layout;
using ExusiAI.Plugin.HomeworkBoard.Models;
using ExusiAI.Plugin.HomeworkBoard.Storage;

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

internal static class BoardTestFixtures
{
    public static readonly string[] SubjectIds = ["chinese", "math", "english", "physics", "chemistry", "biology"];
    public static readonly string[] SubjectNames = ["语文", "数学", "英语", "物理", "化学", "生物"];

    public static BoardItem Item(int index, string text) =>
        new(SubjectIds[index], SubjectNames[index], text.Length == 0 ? [] : [new RichRun { Text = text }]);

    public static List<BoardItem> Six(params string[] texts)
    {
        var list = new List<BoardItem>();
        for (var i = 0; i < SubjectIds.Length; i++)
        {
            list.Add(Item(i, i < texts.Length ? texts[i] : "完成后订正小卷"));
        }

        return list;
    }

    public static IEnumerable<PlannedCell> AllCells(DisplayPlan plan) =>
        plan.Pages.SelectMany(page => page.Rows).SelectMany(row => row.Cells);

    public static string TextOf(DisplayPlan plan, string subjectId) =>
        string.Concat(AllCells(plan).Where(cell => cell.SubjectId == subjectId).Select(cell => cell.Text));
}

/// <summary>真实 BoardView/导出测试用的隔离会话：临时 store、默认六科、静默日志。</summary>
internal sealed class BoardTestSession : IDisposable
{
    private readonly TempLogger logger = new();

    public BoardTestSession(string template = LayoutTemplates.SixRowsTwoColumns, Action<BoardSettings>? configure = null)
    {
        Root = Path.Combine(Path.GetTempPath(), "hb-board-" + Guid.NewGuid().ToString("N"));
        Store = new HomeworkStore(Root);
        var settings = new BoardSettings { Template = template };
        configure?.Invoke(settings);
        if (!Store.TrySaveSettings(settings, out var error))
        {
            throw new InvalidOperationException(error ?? "settings save failed");
        }

        Session = new HomeworkBoardSession(Store, logger);
        Session.Load();
    }

    public string Root { get; }
    public HomeworkStore Store { get; }
    public HomeworkBoardSession Session { get; }

    public void SetRuns(string subjectId, params RichRun[] runs)
    {
        var entry = Session.Day.Entry(subjectId) ?? throw new InvalidOperationException("Missing subject " + subjectId);
        entry.Runs = runs.ToList();
    }

    public void SetText(string subjectId, string text)
    {
        SetRuns(subjectId, string.IsNullOrEmpty(text) ? Array.Empty<RichRun>() : new[] { new RichRun { Text = text } });
    }

    public void Dispose()
    {
        Session.Dispose();
        try
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed class TempLogger : IExtensionLogger
    {
        public void Information(string message) { }
        public void Warning(string message) { }
        public void Error(string message, Exception? exception = null) { }
    }
}
