using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace ClaudeUsageWidgetProvider;

// Official quota command. The CLI owns sign-in; the widget never reads login material on this path.
internal sealed class AntigravityCliClient : IUsageClient
{
    private static readonly string Executable = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin", "agy.exe");
    private readonly Func<CancellationToken, Task<string>> _read;
    private readonly Func<DateTimeOffset> _now;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _sync = new();
    private Task<UsageData?>? _pending;
    private UsageData? _sample;
    private DateTimeOffset _nextPoll;
    private bool _disposed;

    // Process.Start and creation of the redirected pipes are synchronous on Windows.
    internal AntigravityCliClient() : this(token => Task.Run(() => RunAsync(false, token), token), () => DateTimeOffset.UtcNow) { }

    internal AntigravityCliClient(Func<CancellationToken, Task<string>> read, Func<DateTimeOffset> now)
    {
        _read = read;
        _now = now;
    }

    public ServiceType AccountService => ServiceType.Antigravity;
    public string AccountKey => "antigravity:cli";
    public string CredentialPath => "agy usage";
    public string? LastError { get; private set; }

    internal static async Task<bool> IsSupportedAsync()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ANTIGRAVITY_STATE_DB")) ||
            !File.Exists(Executable)) return false;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var help = await RunAsync(true, timeout.Token).ConfigureAwait(false);
            // Older builds must not interpret an unknown subcommand as a model prompt.
            return help.Split('\n').Any(line => line.TrimStart().StartsWith("usage ", StringComparison.Ordinal));
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or OperationCanceledException or InvalidOperationException)
        {
            return false;
        }
    }

    public Task<UsageData?> GetUsageAsync(bool forceRefresh = false)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_pending is { IsCompleted: false }) return _pending;
            var now = _now();
            if (!forceRefresh && _sample != null && now >= _sample.ObservedAt && now < _nextPoll &&
                _sample.Limits.All(limit => limit.ResetUnknown || limit.ResetsAt > now))
                return Task.FromResult<UsageData?>(_sample);
            return _pending = FetchAsync(now);
        }
    }

    private async Task<UsageData?> FetchAsync(DateTimeOffset started)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            var json = await _read(timeout.Token).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            _sample = AntigravityUsageParser.ParseCli(json, _now());
            _nextPoll = started.AddMinutes(1);
            LastError = null;
            return _sample;
        }
        catch (OperationCanceledException)
        {
            LastError = "Antigravity 请求超时，请稍后重试";
        }
        catch (Exception)
        {
            // The CLI can include private account details in its output. Do not log it.
            LastError = "Antigravity 额度查询失败，请检查 agy usage";
        }
        _sample = null;
        return null;
    }

    private static async Task<string> RunAsync(bool help, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(Executable)
        {
            WorkingDirectory = Path.GetDirectoryName(Executable)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        if (help) start.ArgumentList.Add("--help");
        else
        {
            start.ArgumentList.Add("usage");
            start.ArgumentList.Add("--json");
        }
        using var process = Process.Start(start) ?? throw new IOException();
        using var cancel = token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
        });
        process.StandardInput.Close();
        using var output = process.StandardOutput;
        using var error = process.StandardError;
        var stdout = output.ReadToEndAsync(token);
        var stderr = help ? error.ReadToEndAsync(token) : null;
        Task drain = stderr ?? (Task)error.BaseStream.CopyToAsync(Stream.Null, token);
        await Task.WhenAll(stdout, drain, process.WaitForExitAsync(token)).ConfigureAwait(false);
        if (process.ExitCode != 0) throw new IOException();
        return help ? stdout.Result + "\n" + stderr!.Result : stdout.Result;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _shutdown.Cancel();
            _shutdown.Dispose();
        }
    }
}
