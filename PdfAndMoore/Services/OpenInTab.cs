using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;

namespace PdfAndMoore.Services;

/// <summary>
/// Double-clicking a PDF while PDF and Moore is already open shows it as a new tab there (v9.10),
/// instead of starting another window. The newly started copy passes the file's path to the open one
/// over a named pipe that only this Windows user can use, then closes itself.
/// If anything goes wrong, the file simply opens in its own window like before.
/// </summary>
internal static class OpenInTab
{
    // One pipe per Windows sign-in, so two people signed in to the same PC never share one.
    private static readonly string PipeName = "PdfAndMoore.OpenInTab." + System.Diagnostics.Process.GetCurrentProcess().SessionId;
    private const int MaxMessage = 70_000; // bytes; longer than any Windows path
    private static bool _listening;

    /// <summary>Hands the file to a copy that is already open. False = there is none (or it can't take it now).</summary>
    public static bool TrySend(string path, bool asPdf)
    {
        // Several PDFs opened together all knock at once, so a busy or dropped connection gets another try.
        int nobodyThere = 0;
        for (int attempt = 0; attempt < 10 && nobodyThere < 2; attempt++)
        {
            try
            {
                return SendOnce(path, asPdf);
            }
            catch (TimeoutException)
            {
                nobodyThere++;
            }
            catch (IOException)
            {
                Thread.Sleep(60);
            }
            catch
            {
                return false;
            }
        }
        return false;
    }

    private static bool SendOnce(string path, bool asPdf)
    {
        using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        pipe.Connect(600);
        // This copy was just started by a click, so it may let the open window come to the front.
        try { AllowSetForegroundWindow(-1); } catch { }

        using var giveUp = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        return Task.Run(async () =>
        {
            byte[] text = Encoding.UTF8.GetBytes((asPdf ? "pdf" : "open") + "\n" + Path.GetFullPath(path));
            await pipe.WriteAsync(BitConverter.GetBytes(text.Length), giveUp.Token);
            await pipe.WriteAsync(text, giveUp.Token);
            var answer = new byte[1];
            if (await pipe.ReadAsync(answer, giveUp.Token) != 1) throw new IOException("The open copy hung up.");
            return answer[0] == 1;
        }).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Starts taking files from newly started copies. <paramref name="open"/> gets the path and "as PDF",
    /// and answers whether it took the file. Safe to call more than once; only one open copy listens at a time.
    /// </summary>
    public static void Listen(Func<string, bool, Task<bool>> open)
    {
        if (_listening) return;
        _listening = true;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                NamedPipeServerStream pipe;
                try
                {
                    pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 1,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                }
                catch
                {
                    // Another open copy is already listening: take over when it closes.
                    await Task.Delay(1500);
                    continue;
                }
                try
                {
                    await pipe.WaitForConnectionAsync();
                    using var giveUp = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    var size = new byte[4];
                    await pipe.ReadExactlyAsync(size, giveUp.Token);
                    int length = BitConverter.ToInt32(size);
                    if (length is <= 0 or > MaxMessage) continue;
                    var text = new byte[length];
                    await pipe.ReadExactlyAsync(text, giveUp.Token);
                    string[] parts = Encoding.UTF8.GetString(text).Split('\n', 2);
                    bool taken = parts.Length == 2 && File.Exists(parts[1]) && await open(parts[1], parts[0] == "pdf");
                    await pipe.WriteAsync(new[] { taken ? (byte)1 : (byte)0 }, giveUp.Token);
                    await pipe.FlushAsync(giveUp.Token);
                    // Wait for the other side to read the answer and hang up before closing the pipe.
                    await pipe.ReadAsync(size, giveUp.Token);
                }
                catch
                {
                    // A copy went away half way: wait for the next one.
                }
                finally
                {
                    try { pipe.Dispose(); } catch { }
                }
            }
        });
    }

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);
}
