using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

/// <summary>
/// Answers what .NET has allocated and collected and what the JIT has compiled, on a loopback port, so the harness needs
/// no diagnostics tool attached to the host it measures. A connection sends one line (<c>read</c>, or <c>collect</c> for
/// a full collection first) and gets one line of JSON. The runtime finds the class by its name, which has no namespace.
/// </summary>
internal static class StartupHook
{
    public static void Initialize()
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PERF_PROBE_PORT"), CultureInfo.InvariantCulture, out var port))
        {
            return;
        }
        new Thread(() => Serve(port)) { IsBackground = true, Name = "perf probe" }.Start();
    }

    private static void Serve(int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        while (true)
        {
            try
            {
                using var client = listener.AcceptTcpClient();
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII);
                if (reader.ReadLine() == "collect")
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                }
                var info = GC.GetGCMemoryInfo();
                stream.Write(Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture,
                    $$"""{"allocated":{{GC.GetTotalAllocatedBytes()}},"heap":{{GC.GetTotalMemory(false)}},"committed":{{info.TotalCommittedBytes}},"gen0":{{GC.CollectionCount(0)}},"gen2":{{GC.CollectionCount(2)}},"pauseMs":{{GC.GetTotalPauseDuration().TotalMilliseconds}},"compiled":{{System.Runtime.JitInfo.GetCompiledMethodCount(false)}},"compileMs":{{System.Runtime.JitInfo.GetCompilationTime(false).TotalMilliseconds}},"compiledIL":{{System.Runtime.JitInfo.GetCompiledILBytes(false)}}}""") + "\n"));
            }
            catch (IOException)
            {
                // The harness went away; the next connection is another one.
            }
        }
    }
}
