using System.Diagnostics;
using System.Text.Json;
using BiliDesk.Services;

// Launcher for production HLS adapter; takes the native helper's same --self-test request.json arguments.
if (args.Length < 2) throw new ArgumentException("Usage: --self-test descriptor.json [player-binary]");
var descriptor = JsonSerializer.Deserialize<PlaybackDescriptor>(await File.ReadAllTextAsync(args[1]))!;
using var streams = new ProgressiveStreamServer();
var url = streams.Add(descriptor) ?? throw new InvalidOperationException("Expected separate HTTP streams");
using var http = new HttpClient();
var forbidden = await http.GetAsync(new Uri(new Uri(url),"../../unknown/master.m3u8"));
if ((int)forbidden.StatusCode != 403) throw new Exception("Missing capability accepted");
string path = Path.Combine(Path.GetTempPath(),"bilidesk-stream-"+Guid.NewGuid().ToString("N")+".json");
try {
    await File.WriteAllTextAsync(path,JsonSerializer.Serialize(descriptor with { progressiveUrl=url }));
    if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path,UnixFileMode.UserRead|UnixFileMode.UserWrite);
    var start = new ProcessStartInfo(args.Length > 2 ? args[2] : Path.GetFullPath("native/build/BiliDeskPlayer")) { UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true };
    start.ArgumentList.Add(args[0]); start.ArgumentList.Add(path);
    using var process = Process.Start(start)!;
    var output = process.StandardOutput.ReadToEndAsync(); var error=Task.Run(async () => { string? line; while ((line=await process.StandardError.ReadLineAsync()) is not null) Console.Error.WriteLine(line); });
    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(85));
    try { await process.WaitForExitAsync(limit.Token); } catch { process.Kill(true); throw; }
    Console.Write(await output); await error; return process.ExitCode;
} finally { File.Delete(path); }
