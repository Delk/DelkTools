using DelkTools.Modules.Management;

static void Expect(bool result, string test)
{
    if (!result) throw new InvalidOperationException(test);
    Console.WriteLine($"PASS {test}");
}

const string listing = """
Name                Id                 Version   Available   Source
-------------------------------------------------------------------
中文项目            Example.Project    1.0       1.1         winget
Legacy App          ARP\Machine\legacy 2.0
Known App           Example.Known      1.0                   winget
""";
var packages = WingetTable.Parse(listing);
Expect(packages.Count == 3, "WinGet columns preserve all installed rows");
Expect(packages[0] == new WingetRow("中文项目", "Example.Project", "1.0", "1.1", "winget"), "Wide characters preserve exact WinGet package identifiers");
Expect(!packages[1].CanUpdate && packages[1].Source == "", "Unrecognized packages remain unchecked");
Expect(!packages[2].CanUpdate && packages[2].Source == "winget", "Recognized packages can have no upgrade");
var noUpdates = WingetTable.Parse("""
Name                Id                 Version   Source
-------------------------------------------------------
Known App           Example.Known      1.0       winget
""");
Expect(noUpdates.Count == 1 && noUpdates[0].Source == "winget" && noUpdates[0].Available == "",
    "WinGet inventory works when the Available column is missing");
if (args.Contains("--live-winget"))
{
    var result = await ManagementFiles.RunAsync("winget.exe", ["list", "--disable-interactivity", "--output-locale", "en-US"],
        timeout: TimeSpan.FromMinutes(2));
    var live = WingetTable.Parse(result.Output);
    Expect(result.Success && live.Count > 0, "Read-only WinGet list returns a real local software inventory");
    Expect(live.Where(package => package.CanUpdate).All(package => package.Id.Trim() == package.Id &&
        !package.Id.Any(char.IsWhiteSpace) && !package.Version.Any(char.IsWhiteSpace) &&
        !package.Available.Any(char.IsWhiteSpace)), "Live upgrade records keep package ID and version fields intact");
    Console.WriteLine($"WinGet installed={live.Count}, updateable={live.Count(package => package.CanUpdate)}");
}

string redacted = ManagementFiles.Redact("https://user:secret@example.test?token=123 password=hunter2 --api-key value27");
Expect(!redacted.Contains("secret") && !redacted.Contains("123") && !redacted.Contains("hunter2") &&
    !redacted.Contains("value27"), "Credential patterns are redacted");

string root = Path.Combine(Path.GetTempPath(), $"DelkTools-check-{Guid.NewGuid():N}");
Directory.CreateDirectory(root);
try
{
    var initialized = await ManagementFiles.RunAsync("git.exe", ["init", root], root);
    Expect(initialized.Success, "Scratch repository initializes");
    await File.WriteAllTextAsync(Path.Combine(root, "package.json"), "{}");
    await File.WriteAllTextAsync(Path.Combine(root, "README.md"), "# Project");
    Expect(ProjectTools.DetectStack(root).Contains("Node.js"), "Project stack from package manifest");
    var project = await ProjectTools.InspectAsync(root);
    Expect(project.IsGit && project.Changes == 2 && project.Branch.Length > 0, "Git status counts scratch files");
    Expect(ProjectTools.ReadReadme(root) == "# Project", "README reads local text");
    await ScratchGit(["add", "."]);
    await ScratchGit(["-c", "user.name=DelkTools Tests", "-c", "user.email=test@example.invalid", "commit", "-m", "Initial commit"]);
    string remote = Path.Combine(root, "remote-repo.git");
    await ScratchGit(["init", "--bare", remote]);
    await ScratchGit(["remote", "add", "origin", remote]);
    await ScratchGit(["push", "-u", "origin", "HEAD"]);
    Expect(await ProjectTools.CheckRemoteAsync(root, CancellationToken.None) == "本地与远程提交一致",
        "Read-only Git remote check matches an actual scratch upstream");
    using var supervisor = new ProcessSupervisor();
    using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
    listener.Start();
    int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    Expect(PortTable.Read().Any(row => row.ProcessId == Environment.ProcessId && row.Port == port), "Native table finds scratch TCP listener");
    Expect((await ProcessSupervisor.CheckHealthAsync(port.ToString())).StartsWith("健康"), "Local TCP health probe connects to the scratch listener");
    var command = new LaunchCommand { File = "powershell.exe", Arguments = "-NoProfile -Command \"Write-Output 'scratch log'; Start-Sleep -Seconds 20\"", Directory = root };
    supervisor.Start(command);
    Expect(supervisor.Snapshot().ProcessId > 0, "Supervisor samples the process it launched");
    var timeout = DateTime.UtcNow.AddSeconds(8);
    while (!supervisor.GetLog().Contains("scratch log") && DateTime.UtcNow < timeout)
        await Task.Delay(50);
    Expect(supervisor.GetLog().Contains("scratch log"), "Supervisor captures actual process output");
    await supervisor.StopAsync();
    Expect(supervisor.Snapshot().ProcessId == 0, "Stopping waits for the managed process to exit");
    supervisor.Start(new LaunchCommand { File = "cmd.exe", Arguments = "/d /c echo final stdout line", Directory = root });
    timeout = DateTime.UtcNow.AddSeconds(5);
    while (!supervisor.GetLog().Contains("final stdout line") && DateTime.UtcNow < timeout)
        await Task.Delay(50);
    Expect(supervisor.GetLog().Contains("final stdout line"), "Fast-exiting process keeps its final stdout");
    await supervisor.StopAsync();

    string commandFile = Path.Combine(root, "restart check.cmd");
    string restartLog = Path.Combine(root, "restarts.log");
    await File.WriteAllTextAsync(commandFile, "@echo off\r\necho start>>\"%~dp0restarts.log\"\r\nexit /b 7\r\n");
    int failures = 0;
    supervisor.UnexpectedExit += _ => Interlocked.Increment(ref failures);
    supervisor.Start(new LaunchCommand { File = "restart check.cmd", Directory = root }, autoRestart: true);
    timeout = DateTime.UtcNow.AddSeconds(12);
    int starts = 0;
    while (DateTime.UtcNow < timeout)
    {
        if (File.Exists(restartLog)) starts = File.ReadAllLines(restartLog).Length;
        if (starts >= 2 && Volatile.Read(ref failures) >= 1) break;
        await Task.Delay(50);
    }
    await supervisor.StopAsync();
    Expect(starts >= 2 && Volatile.Read(ref failures) >= 1,
        "A failing scratch CMD with a space in its path reports exit and retries when enabled");

    async Task ScratchGit(string[] arguments)
    {
        var result = await ManagementFiles.RunAsync("git.exe", arguments, root);
        if (!result.Success) throw new InvalidOperationException(result.Failure);
    }
}
finally
{
    foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
    Directory.Delete(root, recursive: true);
}
