using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace ExtendDisplayHost;

internal static class Program
{
    private const int Port = 5555;
    private const int TargetFps = 60;
    private const string Bitrate = "14M";

    private static string _ffmpegExe = "ffmpeg";
    private static string _adbExe = "adb";

    private static async Task Main(string[] args)
    {
        Console.WriteLine("=== ExtendDisplay Windows Host ===");

        _ffmpegExe = ResolveExecutable("ffmpeg.exe");
        _adbExe = ResolveExecutable("adb.exe");
        Console.WriteLine($"FFmpeg: {_ffmpegExe}");
        Console.WriteLine($"ADB:    {_adbExe}");

        var monitors = Win32Input.GetMonitors();
        for (int i = 0; i < monitors.Count; i++)
        {
            var m = monitors[i];
            Console.WriteLine($"Monitor [{i}]: {m.Width}x{m.Height} at ({m.Left}, {m.Top})");
        }

        if (monitors.Count < 2)
        {
            Console.WriteLine();
            Console.WriteLine("[WARN] Only 1 monitor detected! Install Virtual Display Driver (VDD) first so Windows has a 2nd monitor.");
            Console.WriteLine("       Continuing anyway using Monitor [0] for testing...");
        }

        int monitorIndex = monitors.Count >= 2 ? 1 : 0;
        if (args.Length > 0 && int.TryParse(args[0], out int parsedIdx) && parsedIdx >= 0 && parsedIdx < monitors.Count)
        {
            monitorIndex = parsedIdx;
        }

        var targetMonitor = monitors[monitorIndex];
        Console.WriteLine($"Using Monitor [{monitorIndex}]: {targetMonitor.Width}x{targetMonitor.Height}");

        string encoder = DetectBestEncoder();
        Console.WriteLine($"Selected H.264 encoder: {encoder}");

        TrySetupAdbReverse();

        var listener = new TcpListener(IPAddress.Loopback, Port);
        listener.Start();
        Console.WriteLine($"Listening on 127.0.0.1:{Port} (USB via adb reverse). Waiting for Poco M4 Pro 4G...");

        while (true)
        {
            using TcpClient client = await listener.AcceptTcpClientAsync();
            client.NoDelay = true;
            Console.WriteLine("[CONNECTED] Android client connected!");

            using var cts = new CancellationTokenSource();
            await HandleClientAsync(client, monitorIndex, targetMonitor, encoder, cts);
            Console.WriteLine("[DISCONNECTED] Waiting for reconnect...");
        }
    }

    private static async Task HandleClientAsync(
        TcpClient client,
        int monitorIndex,
        MonitorRect targetMonitor,
        string encoder,
        CancellationTokenSource cts)
    {
        NetworkStream stream = client.GetStream();
        using Process? ffmpeg = StartFfmpeg(monitorIndex, encoder);
        if (ffmpeg is null)
        {
            Console.WriteLine("[ERROR] Failed to start ffmpeg. Make sure ffmpeg is installed and in PATH.");
            return;
        }

        Task videoTask = Task.Run(async () =>
        {
            byte[] buffer = new byte[65536];
            Stream stdout = ffmpeg.StandardOutput.BaseStream;
            try
            {
                while (!cts.Token.IsCancellationRequested)
                {
                    int read = await stdout.ReadAsync(buffer, cts.Token);
                    if (read <= 0) break;
                    await stream.WriteAsync(buffer.AsMemory(0, read), cts.Token);
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException)
            {
                // Client disconnected or cancelled
            }
            finally
            {
                cts.Cancel();
            }
        });

        Task touchTask = Task.Run(async () =>
        {
            byte[] packet = new byte[9];
            try
            {
                while (!cts.Token.IsCancellationRequested)
                {
                    int offset = 0;
                    while (offset < packet.Length)
                    {
                        int read = await stream.ReadAsync(packet.AsMemory(offset, packet.Length - offset), cts.Token);
                        if (read <= 0) return;
                        offset += read;
                    }

                    byte eventType = packet[0];
                    float x = BinaryPrimitives.ReadSingleBigEndian(packet.AsSpan(1, 4));
                    float y = BinaryPrimitives.ReadSingleBigEndian(packet.AsSpan(5, 4));
                    Win32Input.InjectTouch(targetMonitor, eventType, x, y);
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException)
            {
                // Client disconnected or cancelled
            }
            finally
            {
                cts.Cancel();
            }
        });

        await Task.WhenAny(videoTask, touchTask);
        cts.Cancel();

        try
        {
            if (!ffmpeg.HasExited) ffmpeg.Kill(entireProcessTree: true);
        }
        catch
        {
            // Ignore cleanup errors
        }

        await Task.WhenAll(videoTask, touchTask);
    }

    private static Process? StartFfmpeg(int monitorIndex, string encoder)
    {
        string encoderArgs = encoder switch
        {
            "h264_nvenc" => $"-vf \"hwdownload,format=bgra,format=nv12\" -c:v h264_nvenc -preset p1 -tune ull -rc cbr -b:v {Bitrate} -bf 0 -g {TargetFps}",
            "h264_qsv" => $"-vf \"hwdownload,format=bgra,format=nv12\" -c:v h264_qsv -preset veryfast -low_power 1 -b:v {Bitrate} -bf 0 -g {TargetFps}",
            "h264_amf" => $"-vf \"hwdownload,format=bgra,format=nv12\" -c:v h264_amf -usage ultralowlatency -rc cbr -b:v {Bitrate} -bf 0 -g {TargetFps}",
            "h264_mf" => $"-vf \"hwdownload,format=bgra,format=nv12\" -c:v h264_mf -rate_control cbr -b:v {Bitrate} -bf 0 -g {TargetFps}",
            _ => $"-vf \"hwdownload,format=bgra,format=yuv420p\" -c:v libx264 -preset ultrafast -tune zerolatency -threads 4 -slices 4 -rc-lookahead 0 -sync-lookahead 0 -b:v {Bitrate} -bf 0 -g {TargetFps}"
        };

        string args = $"-loglevel error -f lavfi -i ddagrab=output_idx={monitorIndex}:framerate={TargetFps}:draw_mouse=1 {encoderArgs} -flush_packets 1 -f h264 pipe:1";

        var psi = new ProcessStartInfo
        {
            FileName = _ffmpegExe,
            Arguments = args,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        var proc = Process.Start(psi);
        if (proc is not null)
        {
            _ = Task.Run(async () =>
            {
                while (!proc.StandardError.EndOfStream)
                {
                    string? line = await proc.StandardError.ReadLineAsync();
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        Console.WriteLine($"[ffmpeg] {line}");
                    }
                }
            });
        }
        return proc;
    }

    private static string DetectBestEncoder()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = _ffmpegExe,
                Arguments = "-hide_banner -encoders",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc is null) return "libx264";
            string output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(3000);

            // Check hardware encoders in order of preference
            foreach (string candidate in new[] { "h264_nvenc", "h264_qsv", "h264_amf", "h264_mf" })
            {
                if (output.Contains(candidate, StringComparison.Ordinal) && TestEncoder(candidate))
                {
                    return candidate;
                }
            }
        }
        catch
        {
            // Fall back to software x264
        }
        return "libx264";
    }

    private static bool TestEncoder(string encoder)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = _ffmpegExe,
                Arguments = $"-loglevel quiet -f lavfi -i color=black:s=256x256:d=0.1 -pix_fmt nv12 -c:v {encoder} -f null -",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc is null) return false;
            proc.WaitForExit(5000);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static void TrySetupAdbReverse()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = _adbExe,
                Arguments = $"reverse tcp:{Port} tcp:{Port}",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            proc?.WaitForExit(3000);
            if (proc?.ExitCode == 0)
            {
                Console.WriteLine($"[ADB] USB tunnel active (adb reverse tcp:{Port} tcp:{Port}).");
            }
            else
            {
                Console.WriteLine("[ADB] Could not run 'adb reverse' automatically. Make sure phone is plugged in with USB Debugging ON.");
            }
        }
        catch
        {
            Console.WriteLine("[ADB] 'adb' not found in PATH yet. Run 'adb reverse tcp:5555 tcp:5555' manually once installed.");
        }
    }

    private static string ResolveExecutable(string exeName)
    {
        // 1. Check PATH
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string candidate = Path.Combine(dir.Trim(), exeName);
                if (File.Exists(candidate)) return candidate;
            }
        }

        // 2. Check WinGet Links & Packages folders
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string wingetLink = Path.Combine(localAppData, "Microsoft", "WinGet", "Links", exeName);
        if (File.Exists(wingetLink)) return wingetLink;

        string wingetPackages = Path.Combine(localAppData, "Microsoft", "WinGet", "Packages");
        if (Directory.Exists(wingetPackages))
        {
            try
            {
                string? found = Directory.EnumerateFiles(wingetPackages, exeName, SearchOption.AllDirectories).FirstOrDefault();
                if (found is not null) return found;
            }
            catch
            {
                // Ignore permission errors
            }
        }

        return Path.GetFileNameWithoutExtension(exeName);
    }
}
