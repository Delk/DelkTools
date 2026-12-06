using System.Diagnostics;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;

namespace DelkTools.Modules.Management;

internal sealed class LaunchCommand
{
    public string File { get; set; } = "";
    public string Arguments { get; set; } = "";
    public string Directory { get; set; } = "";
    public string EnvironmentVariables { get; set; } = "";

    internal ProcessStartInfo CreateStartInfo()
    {
        if (string.IsNullOrWhiteSpace(File)) throw new InvalidOperationException("请填写启动程序或脚本。");
        string directory = string.IsNullOrWhiteSpace(Directory) ? AppContext.BaseDirectory : Path.GetFullPath(Directory);
        if (!System.IO.Directory.Exists(directory)) throw new DirectoryNotFoundException($"工作目录不存在：{directory}");
        string file = File.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(file) || file.Contains('\n') || file.Contains('\r') || file.Contains('"'))
            throw new ArgumentException("程序路径含有无效字符。");
        if (file.Contains(Path.DirectorySeparatorChar) || file.Contains(Path.AltDirectorySeparatorChar)
            || System.IO.File.Exists(Path.Combine(directory, file)))
            file = Path.GetFullPath(file, directory);
        string quoted = "\"" + file + "\"";
        var (program, arguments) = Path.GetExtension(file).ToLowerInvariant() switch
        {
            ".bat" or ".cmd" => (Path.Combine(Environment.SystemDirectory, "cmd.exe"), $"/d /s /c \"{quoted} {Arguments}\""),
            ".ps1" => ("powershell.exe", $"-NoProfile -File {quoted} {Arguments}"),
            ".py" => ("python.exe", $"-u {quoted} {Arguments}"),
            ".js" or ".mjs" or ".cjs" => ("node.exe", $"{quoted} {Arguments}"),
            _ => (file, Arguments)
        };
        var info = new ProcessStartInfo
        {
            FileName = program,
            Arguments = arguments,
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (string line in EnvironmentVariables.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int separator = line.IndexOf('=');
            if (separator < 1) throw new FormatException("环境变量应每行填写一个“名称=值”。");
            string name = line[..separator].Trim();
            if (name.Length == 0 || name.Any(char.IsWhiteSpace)) throw new FormatException("环境变量名称不能为空或含空白字符。");
            info.Environment[name] = line[(separator + 1)..];
        }
        return info;
    }
}

internal sealed record ProcessSnapshot(int ProcessId, string Status, TimeSpan Uptime, double Cpu, long Memory)
{
    internal string Display => ProcessId == 0
        ? Status
        : $"{Status}  ｜  PID {ProcessId}  ｜  运行 {Uptime:dd\\.hh\\:mm\\:ss}  ｜  CPU {Cpu:F1}%  ｜  内存 {Memory / 1048576d:F1} MiB";
}

internal sealed class ProcessSupervisor : IDisposable
{
    private static readonly HttpClient HealthClient = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false
    });

    private readonly object gate = new();
    private readonly Queue<string> log = new();
    private Process? process;
    private DateTime startedAt;
    private DateTime sampledAt;
    private TimeSpan cpuTime;
    private double sampledCpu;
    private CancellationTokenSource? pendingRestart;
    private string status = "未启动";
    private bool stoppedByUser;
    private bool disposed;
    private int restartAttempts;
    internal event Action<string>? UnexpectedExit;

    internal void Start(LaunchCommand command, bool autoRestart = false)
    {
        lock (gate)
        {
            CancelRestart();
            restartAttempts = 0;
            StartCore(command, autoRestart);
        }
    }

    internal async Task StopAsync()
    {
        Process? target;
        lock (gate)
        {
            CancelRestart();
            stoppedByUser = true;
            target = process;
            if (target is null)
            {
                status = "已停止";
                return;
            }
            if (!target.HasExited) target.Kill(entireProcessTree: true);
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            lock (gate)
            {
                if (process != target) return;
            }
            await Task.Delay(50, deadline.Token).ConfigureAwait(false);
        }
    }

    internal ProcessSnapshot Snapshot()
    {
        lock (gate)
        {
            if (process is null) return new(0, status, TimeSpan.Zero, 0, 0);
            try
            {
                process.Refresh();
                if (process.HasExited) return new(0, status, TimeSpan.Zero, 0, 0);
                DateTime now = DateTime.UtcNow;
                TimeSpan currentCpu = process.TotalProcessorTime;
                if ((now - sampledAt).TotalSeconds >= 0.5)
                {
                    sampledCpu = Math.Clamp((currentCpu - cpuTime).TotalSeconds /
                        ((now - sampledAt).TotalSeconds * Environment.ProcessorCount) * 100, 0, 100);
                    cpuTime = currentCpu;
                    sampledAt = now;
                }
                return new(process.Id, status, now - startedAt, sampledCpu, process.WorkingSet64);
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return new(0, "进程资源暂不可用", TimeSpan.Zero, 0, 0);
            }
        }
    }

    internal string GetLog(string filter = "")
    {
        lock (gate)
            return string.Join(Environment.NewLine, log.Where(line => line.Contains(filter, StringComparison.OrdinalIgnoreCase)));
    }

    internal static async Task<string> CheckHealthAsync(string endpoint, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(endpoint)) return "未配置健康检查";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            if (int.TryParse(endpoint, out int port) && port is > 0 and <= 65535)
            {
                using var client = new TcpClient();
                await client.ConnectAsync("localhost", port, deadline.Token).ConfigureAwait(false);
                return $"健康 · 本地 TCP {port} 可连接";
            }
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
                || !uri.IsLoopback || uri.UserInfo.Length > 0)
                return "健康检查仅支持本地 TCP 端口，或 HTTP / HTTPS 回环地址。";
            using var response = await HealthClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
            return response.IsSuccessStatusCode ? $"健康 · HTTP {(int)response.StatusCode}" : $"异常 · HTTP {(int)response.StatusCode}";
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return "健康检查超时"; }
        catch (Exception error) when (error is HttpRequestException or SocketException)
        {
            return $"健康检查失败 · {ManagementFiles.Redact(error.Message)}";
        }
    }

    private void StartCore(LaunchCommand command, bool autoRestart)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (process is not null) return;
        var target = new Process { StartInfo = command.CreateStartInfo(), EnableRaisingEvents = true };
        var outputComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errorComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        target.OutputDataReceived += (_, e) => Capture(e.Data, "输出", outputComplete);
        target.ErrorDataReceived += (_, e) => Capture(e.Data, "错误", errorComplete);
        target.Exited += (_, _) => OnExited(target, command, autoRestart, Task.WhenAll(outputComplete.Task, errorComplete.Task));
        try
        {
            target.Start();
            process = target;
            startedAt = sampledAt = DateTime.UtcNow;
            cpuTime = TimeSpan.Zero;
            sampledCpu = 0;
            stoppedByUser = false;
            status = "运行中";
            AddLog("系统", $"已启动，PID {target.Id}");
            target.BeginOutputReadLine();
            target.BeginErrorReadLine();
        }
        catch
        {
            try { if (!target.HasExited) target.Kill(entireProcessTree: true); }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            target.Dispose();
            process = null;
            status = "启动失败";
            throw;
        }

        void Capture(string? line, string level, TaskCompletionSource complete)
        {
            if (line is null) complete.TrySetResult();
            else AddLog(level, line);
        }
    }

    private void OnExited(Process target, LaunchCommand command, bool autoRestart, Task logEnd)
    {
        string? notice = null;
        lock (gate)
        {
            if (process != target) return;
            int exitCode = target.ExitCode;
            process = null;
            _ = ReleaseProcessAsync(target, logEnd);
            status = stoppedByUser ? "已停止" : exitCode == 0 ? "已退出" : $"异常退出 · {exitCode}";
            AddLog("系统", $"{status}，退出代码 {exitCode}");
            if (!stoppedByUser && exitCode != 0)
            {
                notice = status;
                if (autoRestart && !disposed)
                {
                    if (DateTime.UtcNow - startedAt > TimeSpan.FromMinutes(1)) restartAttempts = 0;
                    if (restartAttempts < 3)
                    {
                        restartAttempts++;
                        status = $"等待重启 · {restartAttempts}/3";
                        pendingRestart = new CancellationTokenSource();
                        _ = RestartAfterDelayAsync(command, pendingRestart.Token);
                    }
                    else
                    {
                        status = "异常退出 · 已达到自动重启上限";
                        AddLog("系统", status);
                    }
                }
            }
        }
        if (notice is not null) UnexpectedExit?.Invoke(notice);
    }

    private static async Task ReleaseProcessAsync(Process target, Task logEnd)
    {
        // Detached children can keep inherited stream handles open after their parent exits.
        await Task.WhenAny(logEnd, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
        target.Dispose();
    }

    private async Task RestartAfterDelayAsync(LaunchCommand command, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            lock (gate)
            {
                if (cancellationToken.IsCancellationRequested || disposed) return;
                CancelRestart();
                StartCore(command, true);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            AddLog("系统", $"重启失败：{error.Message}");
            UnexpectedExit?.Invoke("重启失败");
        }
    }

    private void AddLog(string level, string? message)
    {
        if (message is null) return;
        string line = ManagementFiles.Redact(message.Length > 8192 ? message[..8192] : message);
        lock (gate)
        {
            if (disposed) return;
            log.Enqueue($"[{DateTime.Now:HH:mm:ss}] [{level}] {line}");
            if (log.Count > 600) log.Dequeue();
        }
    }

    private void CancelRestart()
    {
        pendingRestart?.Cancel();
        pendingRestart?.Dispose();
        pendingRestart = null;
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            CancelRestart();
            process?.Dispose();
            process = null;
        }
    }
}
