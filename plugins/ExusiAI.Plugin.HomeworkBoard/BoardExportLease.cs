using ExusiAI.Plugin.HomeworkBoard.Models;

namespace ExusiAI.Plugin.HomeworkBoard;

/// <summary>一次性导出租约：取消令牌、冻结输入和互斥所有权在 finally 一并释放。</summary>
internal sealed class BoardExportLease : IDisposable
{
    private readonly HomeworkBoardSession owner;
    private readonly CancellationTokenSource source;
    private int disposed;

    internal BoardExportLease(HomeworkBoardSession owner, BoardPresentationSnapshot snapshot, CancellationToken cancellationToken)
    {
        this.owner = owner;
        Snapshot = snapshot;
        source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    }

    public BoardPresentationSnapshot Snapshot { get; }

    public CancellationToken Token => source.Token;

    public void Cancel()
    {
        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 导出已经收尾并释放了令牌源。
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        owner.ReleaseExport(this);
        source.Dispose();
    }
}
