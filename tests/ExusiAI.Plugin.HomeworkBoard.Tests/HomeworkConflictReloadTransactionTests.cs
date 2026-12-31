using System.Text.Json;
using Avalonia.Headless.XUnit;
using ExusiAI.Extension.Abstractions;
using ExusiAI.Plugin.HomeworkBoard.Models;
using ExusiAI.Plugin.HomeworkBoard.Storage;

namespace ExusiAI.Plugin.HomeworkBoard.Tests;

/// <summary>P1-1：冲突重载必须成为只影响授权日正文的事务；失败/并发取消不清草稿、设置或写保护。</summary>
public sealed class HomeworkConflictReloadTransactionTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "hb-reload-txn-" + Guid.NewGuid().ToString("N"));
    private readonly DateOnly target = DateOnly.FromDateTime(DateTime.Today).AddDays(-1);
    private readonly TestLogger logger = new();

    public void Dispose()
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private HomeworkBoardSession CreateSession(bool remember = true, DateOnly? remembered = null)
    {
        var store = new HomeworkStore(root);
        var settings = new BoardSettings { RememberLastDate = remember, LastDate = HomeworkDay.Format(remembered ?? target) };
        if (remember)
        {
            var saved = store.TrySaveSettings(settings, out var error);
            if (!saved) throw new InvalidOperationException(error);
        }
        var session = new HomeworkBoardSession(store, logger);
        if (!session.Load()) throw new InvalidOperationException(session.LastError);
        return session;
    }

    private static string ExternalJson(DateOnly date, string text, bool bold = true, string? color = "#E96048")
    {
        var settings = new BoardSettings();
        settings.Normalize();
        var day = HomeworkDay.Create(date, settings.ClassName, settings.VisibleSubjects, settings.Template);
        day.Entry("chinese")!.Runs = [new RichRun { Text = text, Bold = bold, Color = color, Highlight = "#5A3A10", Scale = 1.6 }];
        return JsonSerializer.Serialize(day, new JsonSerializerOptions { WriteIndented = true });
    }

    private static void SetDraft(HomeworkBoardSession session, string text, bool bold = false, string? color = "#5CA0F0")
        => session.Day.Entry("chinese")!.Runs = [new RichRun { Text = text, Bold = bold, Color = color, Highlight = "#10405A", Scale = 1.25 }];

    private async Task<HomeworkBoardSession> ConflictWithLocalDraft(string external, string local)
    {
        var session = CreateSession();
        SetDraft(session, "初版已落盘");
        await session.SaveAsync();
        File.WriteAllText(session.Store.DayPath(target), ExternalJson(target, external));
        SetDraft(session, local, bold: true, color: "#5CA0F0");
        await session.SaveAsync();
        if (!session.HasConflict) throw new InvalidOperationException("夹具未形成冲突：" + session.LastError);
        return session;
    }

    private static string Hash(string path) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));

    [AvaloniaFact]
    public async Task Reload_WhenSettingsChangedAndRememberOff_KeepsAuthorizedDateBodyAndSettingsObject()
    {
        using var session = await ConflictWithLocalDraft("外部授权版_设置保留", "本地应被明确放弃的草稿");
        var externalJson = ExternalJson(target, "外部授权版_设置保留");
        var externalHash = Hash(session.Store.DayPath(target));
        session.UpdateSettings(s =>
        {
            s.RememberLastDate = false;
            s.ClassName = "设置修改保留班";
        });
        await session.SaveAsync();
        Assert.True(session.HasConflict);
        Assert.Equal(HomeworkSavePhase.Failed, session.SaveStatus.Phase);
        Assert.False(session.Settings.RememberLastDate);
        Assert.Equal("设置修改保留班", session.Settings.ClassName);

        var reloaded = await session.ReloadAfterConflictAsync();

        Assert.True(reloaded, session.LastError);
        Assert.Equal(target, session.CurrentDate);
        Assert.False(session.HasConflict);
        Assert.False(session.Settings.RememberLastDate);
        Assert.Equal("设置修改保留班", session.Settings.ClassName);
        Assert.Equal("外部授权版_设置保留", session.Day.Entry("chinese")!.PlainText);
        Assert.True(session.Day.Entry("chinese")!.Runs[0].Bold);
        Assert.Equal("#E96048", session.Day.Entry("chinese")!.Runs[0].Color);
        Assert.Equal(externalHash, Hash(session.Store.DayPath(target)));
        Assert.Equal(externalJson, File.ReadAllText(session.Store.DayPath(target)));
        Assert.Equal(HomeworkSavePhase.Idle, session.SaveStatus.Phase);
        Assert.Equal(target, session.SaveStatus.Date);
        Assert.Equal("外部授权版_设置保留", new HomeworkStore(root).LoadDay(target, new BoardSettings()).Entry("chinese")!.PlainText);
        SetDraft(session, "重载后仅保存到原日期");
        await session.SaveAsync();
        Assert.Equal(HomeworkSavePhase.Saved, session.SaveStatus.Phase);
        Assert.Equal("重载后仅保存到原日期", new HomeworkStore(root).LoadDay(target, new BoardSettings()).Entry("chinese")!.PlainText);
    }

    [AvaloniaFact]
    public async Task Reload_WhenDiskRememberedDateMovedElsewhere_DoesNotFollowIt()
    {
        using var session = await ConflictWithLocalDraft("外部旧日版_不能被记忆日期带走", "本地旧日草稿");
        var externalHash = Hash(session.Store.DayPath(target));
        var diskSettings = new BoardSettings { RememberLastDate = true, LastDate = HomeworkDay.Format(DateOnly.FromDateTime(DateTime.Today)) };
        File.WriteAllText(session.Store.SettingsPath, JsonSerializer.Serialize(diskSettings, new JsonSerializerOptions { WriteIndented = true }));

        var reloaded = await session.ReloadAfterConflictAsync();

        Assert.True(reloaded, session.LastError);
        Assert.Equal(target, session.CurrentDate);
        Assert.Equal(target, DateOnly.Parse(session.Day.Date));
        Assert.Equal("外部旧日版_不能被记忆日期带走", session.Day.Entry("chinese")!.PlainText);
        Assert.False(session.HasConflict);
        Assert.Equal(externalHash, Hash(session.Store.DayPath(target)));
        Assert.Equal(HomeworkSavePhase.Idle, session.SaveStatus.Phase);
        Assert.Contains("外部旧日版", new HomeworkStore(root).LoadDay(target, new BoardSettings()).Entry("chinese")!.PlainText);
    }

    [AvaloniaFact]
    public async Task Reload_SettingsStillUnsavedAndWriteFailing_PreservesSettingsDirtyForRetry()
    {
        using var session = await ConflictWithLocalDraft("外部版_设置未保存仍保留", "本地草稿_设置写失败不能丢");
        var path = session.Store.SettingsPath;
        session.Store.BeforeWriteForTests = candidate =>
        {
            if (string.Equals(candidate, path, StringComparison.OrdinalIgnoreCase))
                throw new IOException("fixture settings write failure");
        };
        session.UpdateSettings(s =>
        {
            s.RememberLastDate = true;
            s.ClassName = "未保存的新设置班";
        });
        await session.SaveAsync();
        Assert.True(session.HasConflict);
        Assert.Equal(HomeworkSavePhase.Failed, session.SaveStatus.Phase);
        Assert.False(string.IsNullOrWhiteSpace(session.SaveStatus.Error));
        var failureBeforeReload = session.LastError;

        var reloaded = await session.ReloadAfterConflictAsync();

        Assert.True(reloaded, session.LastError);
        Assert.Equal(target, session.CurrentDate);
        Assert.Equal("外部版_设置未保存仍保留", session.Day.Entry("chinese")!.PlainText);
        Assert.False(session.HasConflict);
        Assert.Equal("未保存的新设置班", session.Settings.ClassName);
        Assert.True(session.Settings.RememberLastDate);
        Assert.False(string.IsNullOrWhiteSpace(failureBeforeReload));
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (session.SaveStatus.Phase != HomeworkSavePhase.Failed && DateTime.UtcNow < deadline)
            await Task.Delay(25);
        Assert.Equal(HomeworkSavePhase.Failed, session.SaveStatus.Phase);
        Assert.Contains("fixture settings write failure", session.SaveStatus.Error);
        Assert.Contains("fixture settings write failure", session.LastError);
        Assert.Equal("未保存的新设置班", session.Settings.ClassName);
        Assert.True(session.Settings.RememberLastDate);
        session.Store.BeforeWriteForTests = null;
        await session.SaveAsync();
        Assert.Equal(HomeworkSavePhase.Saved, session.SaveStatus.Phase);
        Assert.Equal("未保存的新设置班", new HomeworkStore(root).LoadSettings().ClassName);
    }

    [AvaloniaFact]
    public async Task Reload_DeletedExternal_RequiresSeparateExplicitAcceptanceAndNeverMarksSaved()
    {
        using var session = CreateSession();
        SetDraft(session, "删除前已落盘");
        await session.SaveAsync();
        var path = session.Store.DayPath(target);
        File.Delete(path);
        SetDraft(session, "外部已删除_本地草稿必须保留");
        await session.SaveAsync();
        Assert.True(session.HasConflict);
        Assert.Equal("missing", session.Conflict!.DiskKind);

        Assert.False(await session.ReloadAfterConflictAsync());
        Assert.True(session.HasConflict);
        Assert.Equal("missing", session.Conflict!.DiskKind);
        Assert.False(File.Exists(path));
        Assert.Contains("外部已删除_本地草稿必须保留", session.LocalDraftPreview);
        Assert.Contains("删除", session.LastError);

        Assert.True(await session.ReloadAfterConflictAsync(acceptExternalDeletion: true), session.LastError);
        Assert.False(session.HasConflict);
        Assert.False(File.Exists(path));
        Assert.Equal(string.Empty, session.Day.Entry("chinese")!.PlainText);
        Assert.Equal(HomeworkSavePhase.Idle, session.SaveStatus.Phase);
    }

    [AvaloniaFact]
    public async Task Reload_DiskChangesAfterRead_RejectsHandoffAndUpdatesBaselineWithoutClearingProtection()
    {
        using var session = await ConflictWithLocalDraft("读取时的外部第二版", "交接前磁盘再变仍需保留的草稿");
        var path = session.Store.DayPath(target);
        var afterReadEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAfterRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Store.AfterReloadConflictReadForTests = () =>
        {
            afterReadEntered.TrySetResult();
            releaseAfterRead.Task.GetAwaiter().GetResult();
        };
        var pending = Task.Run(() => session.ReloadAfterConflictAsync());
        await afterReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var thirdJson = ExternalJson(target, "读取后磁盘第三版_授权已经过期");
        File.WriteAllText(path, thirdJson);
        releaseAfterRead.TrySetResult();

        var reloaded = await pending.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(reloaded);
        Assert.True(session.HasConflict, "读后磁盘身份改变必须重新比较，不能解除写保护");
        Assert.Equal(thirdJson, session.Conflict!.DiskText);
        Assert.Equal(thirdJson, File.ReadAllText(path));
        Assert.Contains("交接前磁盘再变仍需保留的草稿", session.LocalDraftPreview);
        Assert.Equal(HomeworkSavePhase.Failed, session.SaveStatus.Phase);
        Assert.False(await session.RetrySaveAsync());
        Assert.Equal(thirdJson, File.ReadAllText(path));
    }

    [AvaloniaFact]
    public async Task Reload_DisposedDuringRead_LeavesDiskProtectionAndDraftUntouched()
    {
        var session = await ConflictWithLocalDraft("销毁竞态外部第二版", "销毁竞态_不能丢的本地草稿");
        try
        {
            var path = session.Store.DayPath(target);
            var beforeHash = Hash(path);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.Store.BeforeReloadConflictReadForTests = () =>
            {
                entered.TrySetResult();
                release.Task.GetAwaiter().GetResult();
            };
            var pending = Task.Run(() => session.ReloadAfterConflictAsync());
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            session.Dispose();
            release.TrySetResult();

            var reloaded = await pending.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(reloaded);
            Assert.NotNull(session.Store.GetConflictInfo(target));
            Assert.Equal(beforeHash, Hash(path));
            Assert.Contains("销毁竞态_不能丢的本地草稿", session.LocalDraftPreview);
        }
        finally { session.Dispose(); }
    }

    [AvaloniaFact]
    public async Task Reload_StopPreparationDuringRead_CannotAdoptExternalOrPersistDraftOverConflict()
    {
        using var session = await ConflictWithLocalDraft("停机竞态外部第二版", "停机竞态_本地草稿仍须留存");
        var path = session.Store.DayPath(target);
        var externalJson = File.ReadAllText(path);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Store.BeforeReloadConflictReadForTests = () =>
        {
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
        };
        var pending = Task.Run(() => session.ReloadAfterConflictAsync());
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stop = session.PrepareForStopAsync(CancellationToken.None);
        var frozen = false;
        for (var i = 0; i < 100 && !frozen; i++)
        {
            frozen = session.IsStopFrozen;
            if (!frozen) await Task.Delay(10);
        }
        Assert.True(frozen, "停机准备应先冻结新写入，再等待正在进行的重载过渡");
        release.TrySetResult();

        var reloaded = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        var stopResult = await stop.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(reloaded);
        Assert.False(stopResult.IsDurable);
        Assert.Equal(ExtensionStopPreparationStatus.Failed, stopResult.Status);
        Assert.True(session.HasConflict);
        Assert.Equal(externalJson, File.ReadAllText(path));
        Assert.Contains("停机竞态_本地草稿仍须留存", session.LocalDraftPreview);
    }

    [AvaloniaFact]
    public async Task Reload_EditAttemptDuringRead_IsRefusedAndOriginalStateSurvives()
    {
        using var session = await ConflictWithLocalDraft("编辑竞态外部第二版", "编辑竞态_已存在草稿");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Store.BeforeReloadConflictReadForTests = () =>
        {
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
        };
        var pending = Task.Run(() => session.ReloadAfterConflictAsync());
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var originalName = SubjectCatalog.DisplayName(session.Settings, "chinese");
        Assert.False(session.RenameSubject("chinese", "等待期间不允许的改名"));
        Assert.False(session.AddCustomSubject("等待期间不允许的新科目"));
        release.TrySetResult();
        var reloaded = await pending.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(reloaded, session.LastError);
        Assert.Equal(originalName, SubjectCatalog.DisplayName(session.Settings, "chinese"));
        Assert.Equal("编辑竞态外部第二版", session.Day.Entry("chinese")!.PlainText);
        Assert.False(session.HasConflict);
    }

    [AvaloniaFact]
    public async Task Reload_ExternalDeletedAfterRead_RejectsHandoffAndRequiresFreshExplicitConfirmation()
    {
        using var session = await ConflictWithLocalDraft("读取时仍存在的第二版", "读后被删_本地草稿仍须保留");
        var path = session.Store.DayPath(target);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Store.AfterReloadConflictReadForTests = () =>
        {
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
        };
        var pending = Task.Run(() => session.ReloadAfterConflictAsync(acceptExternalDeletion: true));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        File.Delete(path);
        release.TrySetResult();

        Assert.False(await pending.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.True(session.HasConflict);
        Assert.Equal("missing", session.Conflict!.DiskKind);
        Assert.False(File.Exists(path));
        Assert.Equal(HomeworkSavePhase.Failed, session.SaveStatus.Phase);
        Assert.Contains("读后被删_本地草稿仍须保留", session.LocalDraftPreview);
        Assert.False(await session.RetrySaveAsync());
        Assert.False(File.Exists(path));
        session.Store.AfterReloadConflictReadForTests = null;
        Assert.False(await session.ReloadAfterConflictAsync());
        Assert.True(session.HasConflict);
        Assert.Contains("读后被删_本地草稿仍须保留", session.LocalDraftPreview);
    }

    [AvaloniaFact]
    public async Task Confirm_SettingsWriteFails_CommitsBodyButReturnsFalseWithSettingsStillDirtyUntilRetry()
    {
        using var session = await ConflictWithLocalDraft("确认前的旧磁盘版", "确认覆盖后的正文必须回读落盘");
        var dayPath = session.Store.DayPath(target);
        var settingsPath = session.Store.SettingsPath;
        session.Store.BeforeWriteForTests = candidate =>
        {
            if (string.Equals(candidate, settingsPath, StringComparison.OrdinalIgnoreCase))
                throw new IOException("fixture confirm settings write failure");
        };
        session.UpdateSettings(s => s.ClassName = "确认后仍未保存的设置班");
        await session.SaveAsync();
        Assert.True(session.HasConflict);
        Assert.Equal(HomeworkSavePhase.Failed, session.SaveStatus.Phase);

        var confirmed = await session.ConfirmConflictRecoveryAsync();

        Assert.False(confirmed, "设置没有落盘时不得把整体结果报告为 Saved");
        Assert.False(session.HasConflict, "正文授权覆盖已提交，冲突应只在正文回读成功后解除");
        Assert.Equal("确认覆盖后的正文必须回读落盘", new HomeworkStore(root).LoadDay(target, new BoardSettings()).Entry("chinese")!.PlainText);
        // 新store从磁盘重新解析，足以证明正文落盘；JSON默认转义中文，不能用未转义字面量检查原始字节。
        Assert.Equal("确认后仍未保存的设置班", session.Settings.ClassName);
        Assert.Equal(HomeworkSavePhase.Failed, session.SaveStatus.Phase);
        Assert.Contains("fixture confirm settings write failure", session.SaveStatus.Error);
        Assert.Contains("fixture confirm settings write failure", session.LastError);
        Assert.NotEqual("确认后仍未保存的设置班", new HomeworkStore(root).LoadSettings().ClassName);
        session.Store.BeforeWriteForTests = null;
        await session.SaveAsync();
        Assert.Equal(HomeworkSavePhase.Saved, session.SaveStatus.Phase);
        Assert.Equal("确认后仍未保存的设置班", new HomeworkStore(root).LoadSettings().ClassName);
    }

    [AvaloniaFact]
    public async Task Confirm_InFlightWrite_RejectsRepeatedConfirmAndLeavesFirstAuthorizedCommitIntact()
    {
        using var session = await ConflictWithLocalDraft("并发确认的旧磁盘版", "并发确认只能提交一次的本地草稿");
        var dayPath = session.Store.DayPath(target);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Store.BeforeWriteForTests = candidate =>
        {
            if (!string.Equals(candidate, dayPath, StringComparison.OrdinalIgnoreCase)) return;
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
        };
        var first = Task.Run(() => session.ConfirmConflictRecoveryAsync());
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var repeated = Task.Run(() => session.ConfirmConflictRecoveryAsync());
        await Task.Delay(80);
        Assert.False(repeated.IsCompleted, "重复确认应等待独占过渡，而不能并发进入写盘或提前报告成功");
        release.TrySetResult();

        Assert.True(await first.WaitAsync(TimeSpan.FromSeconds(5)), session.LastError);
        Assert.False(await repeated.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(session.HasConflict);
        Assert.Equal("并发确认只能提交一次的本地草稿", new HomeworkStore(root).LoadDay(target, new BoardSettings()).Entry("chinese")!.PlainText);
        Assert.Equal(HomeworkSavePhase.Saved, session.SaveStatus.Phase);
        Assert.False(session.IsTransitioning);
        session.Store.BeforeWriteForTests = null;
    }

    private sealed class TestLogger : IExtensionLogger
    {
        public void Information(string message) { }
        public void Warning(string message) { }
        public void Error(string message, Exception? exception = null) { }
    }
}
