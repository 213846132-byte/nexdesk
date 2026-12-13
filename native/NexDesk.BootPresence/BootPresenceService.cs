using System.ServiceProcess;

namespace NexDesk.BootPresence;

internal sealed class BootPresenceService : ServiceBase
{
    private CancellationTokenSource? _lifetime;
    private Task? _worker;

    internal BootPresenceService()
    {
        ServiceName = Program.ServiceName;
        CanStop = true;
        CanShutdown = true;
    }

    protected override void OnStart(string[] args)
    {
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "NexDeskBootPresence", "presence.json");
        var config = PresenceConfig.Read(path);
        _lifetime = new CancellationTokenSource();
        var token = _lifetime.Token;
        _worker = Task.Run(() => RunWorkerAsync(config, token), token);
    }

    private static async Task RunWorkerAsync(PresenceConfig config, CancellationToken stopping)
    {
        try { await new PresenceClient(config).RunAsync(stopping); }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        catch
        {
            // Let the SCM apply its configured recovery policy for an unexpected worker failure.
            Environment.Exit(1);
        }
    }

    protected override void OnStop()
    {
        if (_lifetime == null) return;
        _lifetime.Cancel();
        try { _worker?.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        finally
        {
            _lifetime.Dispose();
            _lifetime = null;
            _worker = null;
        }
    }

    protected override void OnShutdown() => OnStop();
}
