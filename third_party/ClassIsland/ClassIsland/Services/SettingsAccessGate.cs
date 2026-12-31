using System;
using ClassIsland.Shared.Enums;
using Microsoft.Extensions.Logging;
using System.Threading;
using System.Threading.Tasks;

namespace ClassIsland.Services;

/// <summary>一次设置访问判定所依据的不可变输入；Fingerprint 只用于内存比较，不记录到日志。</summary>
public readonly record struct SettingsAuthorizationContext(bool EditingDisabled, AuthorizeLevel RequiredLevel, string Fingerprint);

public enum SettingsAuthorizationOutcome
{
    Granted,
    Denied,
    Failed,
    Stale
}

/// <summary>
/// 设置编辑的单一授权入口。成功的授权只在同一策略/凭据快照内复用，并发生效；
/// 策略重载或宿主会话失效会递增代次，旧弹框的结果不能再使新快照获权。
/// </summary>
public sealed class SettingsAccessGate
{
    private readonly object _sync = new();
    private readonly Func<SettingsAuthorizationContext> _readContext;
    private readonly Func<AuthorizeLevel, Task<bool>> _authorize;
    private readonly ILogger _logger;
    private long _generation;
    private long _nextFlightId;
    private long _inflightId;
    private Task<SettingsAuthorizationOutcome>? _inflight;
    private string? _inflightFingerprint;
    private long _inflightGeneration;
    private string? _authorizedFingerprint;

    public SettingsAccessGate(Func<SettingsAuthorizationContext> readContext,
        Func<AuthorizeLevel, Task<bool>> authorize, ILogger logger)
    {
        _readContext = readContext;
        _authorize = authorize;
        _logger = logger;
    }

    public void Invalidate()
    {
        lock (_sync)
        {
            // 失效必须同时脱离旧单飞：旧弹框仍在等待时，新策略/新进入意图应立即拥有自己的判定槽，
            // 旧任务完成时因编号不再匹配而不能清掉新任务。旧调用方仍会收到 Stale。
            _generation++;
            _authorizedFingerprint = null;
            _inflight = null;
            _inflightId = 0;
            _inflightFingerprint = null;
            _inflightGeneration = 0;
        }
    }

    /// <summary>仅用于界面判断；不会触发新的授权框。</summary>
    public bool IsAuthorizedForCurrentContext()
    {
        try
        {
            var context = _readContext();
            lock (_sync)
            {
                return !context.EditingDisabled && _authorizedFingerprint == context.Fingerprint;
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 覆盖同一策略快照的并发请求：只有一次真实 AuthorizeByLevel 调用。
    /// 调用方取消等待不会取消共享判定；判定返回前代次或策略已变化则结果作废并重新判定。
    /// </summary>
    public async Task<bool> EnsureAuthorizedAsync(CancellationToken cancellationToken = default)
    {
        {
            cancellationToken.ThrowIfCancellationRequested();
            SettingsAuthorizationContext context;
            try
            {
                context = _readContext();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "无法读取设置授权上下文，已拒绝访问。");
                return false;
            }

            Task<SettingsAuthorizationOutcome>? flight = null;
            lock (_sync)
            {
                if (context.EditingDisabled)
                {
                    _generation++;
                    _authorizedFingerprint = null;
                    _inflight = null;
                    _inflightId = 0;
                    _inflightFingerprint = null;
                    _inflightGeneration = 0;
                    return false;
                }

                // 配置事件可能尚未到达。只要本入口实际观察到不同指纹，就把旧缓存与旧飞行一起作废，
                // 即使之后指纹又回到原值，也不能视为同一快照或让旧弹框结果复活。
                var observedSnapshotChange = (_authorizedFingerprint is not null
                        && !string.Equals(_authorizedFingerprint, context.Fingerprint, StringComparison.Ordinal))
                    || (_inflight is not null && _inflightGeneration == _generation
                        && !string.Equals(_inflightFingerprint, context.Fingerprint, StringComparison.Ordinal));
                if (observedSnapshotChange)
                {
                    _generation++;
                    _authorizedFingerprint = null;
                    _inflight = null;
                    _inflightId = 0;
                    _inflightFingerprint = null;
                    _inflightGeneration = 0;
                }

                if (_authorizedFingerprint == context.Fingerprint)
                {
                    return true;
                }

                // 只有同一策略快照、同一失效代次的等待才能共享；显式失效留下的旧槽不能占用新请求。
                if (_inflight is not null && (_inflightGeneration != _generation
                    || !string.Equals(_inflightFingerprint, context.Fingerprint, StringComparison.Ordinal)))
                {
                    _inflight = null;
                    _inflightId = 0;
                    _inflightFingerprint = null;
                    _inflightGeneration = 0;
                }

                if (_inflight is null)
                {
                    var id = ++_nextFlightId;
                    var completion = new TaskCompletionSource<SettingsAuthorizationOutcome>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    _inflightId = id;
                    _inflightFingerprint = context.Fingerprint;
                    _inflightGeneration = _generation;
                    _inflight = completion.Task;
                    flight = completion.Task;
                    _ = RunAuthorizationAsync(context, id, _generation, completion);
                }

                flight ??= _inflight;
            }

            if (flight is null)
            {
                return false;
            }
            // 调用方取消只结束自己的等待，不取消共享验证；RunAuthorizationAsync仍会按当前代次收尾。
            var outcome = await flight.WaitAsync(cancellationToken).ConfigureAwait(true);
            if (outcome is SettingsAuthorizationOutcome.Denied or SettingsAuthorizationOutcome.Failed)
            {
                return false;
            }
            // Stale（验证期间代次或策略已变化）或 Granted 后立即失效：旧调用方一律不沿用结果。
            // 新的用户动作会重新调用本入口，届时再共享新的验证；这里不隐式开启第二个授权框。
            return outcome == SettingsAuthorizationOutcome.Granted && IsAuthorizedForCurrentContext();
        }
    }

    private async Task RunAuthorizationAsync(SettingsAuthorizationContext context, long flightId,
        long generation, TaskCompletionSource<SettingsAuthorizationOutcome> completion)
    {
        SettingsAuthorizationOutcome outcome;
        try
        {
            outcome = await _authorize(context.RequiredLevel).ConfigureAwait(true)
                ? SettingsAuthorizationOutcome.Granted
                : SettingsAuthorizationOutcome.Denied;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "设置授权验证异常，已拒绝访问。");
            outcome = SettingsAuthorizationOutcome.Failed;
        }

        try
        {
            lock (_sync)
            {
                if (outcome == SettingsAuthorizationOutcome.Granted)
                {
                    var stillCurrent = generation == _generation;
                    if (stillCurrent)
                    {
                        try
                        {
                            var latest = _readContext();
                            stillCurrent = !latest.EditingDisabled && latest.Fingerprint == context.Fingerprint;
                        }
                        catch
                        {
                            stillCurrent = false;
                        }
                    }
                    if (stillCurrent)
                    {
                        _authorizedFingerprint = context.Fingerprint;
                    }
                    else
                    {
                        outcome = SettingsAuthorizationOutcome.Stale;
                    }
                }
                if (_inflightId == flightId)
                {
                    _inflight = null;
                    _inflightId = 0;
                    _inflightFingerprint = null;
                    _inflightGeneration = 0;
                }
            }
            completion.TrySetResult(outcome);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "设置授权收尾异常，已拒绝访问。");
            completion.TrySetResult(SettingsAuthorizationOutcome.Failed);
        }
    }
}
