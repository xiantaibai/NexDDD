/// <summary>在同一租户或不同租户制造排队、拒绝及退出，确认释放不污染下一次写入。</summary>
static class LimitChecks
{
    internal static async Task<object> Run()
    {
        var gate = new AccountGate(1);
        var key = (11L, 701L);
        var wait = TimeSpan.FromSeconds(2);
        using (await gate.Enter(key, wait, default))
        {
            using var cancel = new CancellationTokenSource();
            var queued = gate.Enter(key, wait, cancel.Token);
            Check(!queued.IsCompleted, "同键未限制在途写入");
            using (await gate.Enter((22, 701), wait, default))
            using (await gate.Enter((11, 702), wait, default))
                Check(gate.Count == 3, "不同键独立获取");
            try { using var full = await gate.Enter(key, wait, default); throw new Exception("队列超限"); }
            catch (QueueFullException) { }
            cancel.Cancel();
            try { using var item = await queued; throw new Exception("取消未生效"); }
            catch (OperationCanceledException) { }
            try { using var item = await gate.Enter(key, TimeSpan.FromMilliseconds(20), default); throw new Exception("等待未超时"); }
            catch (TimeoutException) { }
        }
        try { using var item = await gate.Enter(key, wait, default); throw new IOException("注入持有期间异常"); }
        catch (IOException) { }
        using (await gate.Enter(key, wait, default)) Check(gate.Count == 1, "异常后重入");
        Check(gate.Count == 0, "空闲键回收");
        return new { perKey = 1, fullRejected = 1, canceled = 1, timedOut = 1, exceptionReleased = true, idle = gate.Count };
    }
}
