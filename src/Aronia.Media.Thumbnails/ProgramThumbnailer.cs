using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Aronia.Hosting;
using Aronia.Webhooks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Aronia.Media.Thumbnails;

/// <summary>
/// Pictures of PDFs and videos (docs/spec/10-platform.md#media), made by pdftoppm and ffmpeg as processes of their own: a file
/// that crashes or stalls one takes nothing of the host with it. A program that isn't installed leaves its files without thumbnails.
/// </summary>
public sealed class ProgramThumbnailer : IThumbnailer
{
    /// <summary>The longest side of the picture made, in pixels; the core makes the sizes the admin asks for from it.</summary>
    private const int Side = 1600;

    /// <summary>The most a program may write: a PNG of <see cref="Side"/> × <see cref="Side"/> pixels can't be larger.</summary>
    private const long MaxOutput = 16L * 1024 * 1024;

    private const int MaxErrorLength = 2000;

    /// <summary>The videos the core recognizes, each with the one demuxer ffmpeg may open it with.</summary>
    private static readonly Dictionary<string, string> Demuxers = new(StringComparer.Ordinal)
    {
        ["video/mp4"] = "mov",
        ["video/quicktime"] = "mov",
        ["video/webm"] = "matroska",
        ["video/x-msvideo"] = "avi",
    };

    private readonly string? _ffmpeg;
    private readonly string? _pdftoppm;
    private readonly TimeSpan _timeout;

    public ProgramThumbnailer(ThumbnailOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _ffmpeg = Find(options.Ffmpeg);
        _pdftoppm = Find(options.Pdftoppm);
        _timeout = options.Timeout;
        MediaTypes = [.. _pdftoppm is null ? [] : (string[])["application/pdf"], .. _ffmpeg is null ? [] : Demuxers.Keys.ToArray()];
        Missing = [.. new[] { (options.Ffmpeg, _ffmpeg), (options.Pdftoppm, _pdftoppm) }
            .Where(p => !string.IsNullOrWhiteSpace(p.Item1) && p.Item2 is null).Select(p => p.Item1!)];
    }

    public IReadOnlyCollection<string> MediaTypes { get; }

    /// <summary>The programs asked for that weren't found.</summary>
    internal IReadOnlyList<string> Missing { get; }

    public Task MakeAsync(string path, string mediaType, string outputPath, CancellationToken cancellationToken)
    {
        // A full path starts with a root, so a program can't take it for an option.
        var file = Path.GetFullPath(path);
        var side = Side.ToString(CultureInfo.InvariantCulture);
        if (mediaType == "application/pdf" && _pdftoppm is not null)
        {
            return RunAsync(_pdftoppm, file, ["-f", "1", "-l", "1", "-singlefile", "-scale-to", side, "-png", file], outputPath, cancellationToken);
        }
        if (_ffmpeg is not null && Demuxers.TryGetValue(mediaType, out var demuxer))
        {
            // Only the demuxer of the type the core sniffed, and only local files: a playlist can't make ffmpeg fetch or read anything
            // else. Of a frame a second over the first six, the most typical one, so a video that fades in doesn't get a black thumbnail.
            return RunAsync(_ffmpeg, file,
            [
                "-nostdin", "-hide_banner", "-loglevel", "error", "-threads", "1", "-protocol_whitelist", "file", "-skip_frame", "noref", "-f", demuxer, "-i", "file:" + file,
                "-map", "0:v:0", "-vf", $"select='isnan(prev_selected_t)+gte(t-prev_selected_t,1)',scale=w='min({side},iw)':h='min({side},ih)':force_original_aspect_ratio=decrease,thumbnail=n=6",
                "-frames:v", "1", "-threads", "1", "-f", "image2pipe", "-c:v", "png", "-pix_fmt", "rgb24", "pipe:1",
            ], outputPath, cancellationToken);
        }
        throw new InvalidImageException($"nothing here makes a picture of a {mediaType} file");
    }

    private async Task RunAsync(string program, string file, string[] arguments, string outputPath, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(program) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
        // The host's environment holds its secrets (connection strings, keys): the program gets only what it needs to start.
        var kept = Kept.Where(start.Environment.ContainsKey).ToDictionary(name => name, name => start.Environment[name]);
        start.Environment.Clear();
        foreach (var (name, value) in kept)
        {
            start.Environment[name] = value;
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(_timeout);
        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            throw new InvalidImageException($"{Path.GetFileName(program)} couldn't be started: {ex.Message}", ex);
        }
        try
        {
            process.StandardInput.Close();
            var errors = ReadErrorsAsync(process.StandardError, limit.Token);
            try
            {
                await CopyAsync(process.StandardOutput.BaseStream, outputPath, program, limit.Token).ConfigureAwait(false);
                await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            }
            catch
            {
                // Ends the reading of its errors too.
                await limit.CancelAsync().ConfigureAwait(false);
                await ((Task)errors).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                throw;
            }
            var said = await errors.ConfigureAwait(false);
            if (process.ExitCode != 0 || new FileInfo(outputPath).Length == 0)
            {
                throw new InvalidImageException($"{Path.GetFileName(program)} made no picture (exit code {process.ExitCode}){(said.Length > 0 ? ": " + said.Replace(file, "the file", StringComparison.Ordinal) : "")}");
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidImageException($"{Path.GetFileName(program)} took longer than {_timeout.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture)} seconds");
        }
        finally
        {
            Stop(process);
        }
    }

    /// <summary>What a program may see of the host's environment: where programs and libraries are, and where temporary files go.</summary>
    private static readonly string[] Kept = ["PATH", "LD_LIBRARY_PATH", "DYLD_LIBRARY_PATH", "FONTCONFIG_FILE", "FONTCONFIG_PATH", "TMPDIR", "TEMP", "TMP", "SystemRoot"];

    private static async Task CopyAsync(Stream from, string outputPath, string program, CancellationToken cancellationToken)
    {
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Options = FileOptions.Asynchronous };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        await using var file = new FileStream(outputPath, options);
        var buffer = new byte[81920];
        int read;
        while ((read = await from.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (file.Position + read > MaxOutput)
            {
                throw new InvalidImageException($"{Path.GetFileName(program)} wrote more than {MaxOutput / (1024 * 1024)} MB");
            }
            await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The start of what the program says went wrong, on one line; the rest is read and dropped, or the program would wait.</summary>
    private static async Task<string> ReadErrorsAsync(StreamReader errors, CancellationToken cancellationToken)
    {
        var said = new StringBuilder();
        var buffer = new char[1024];
        int read;
        while ((read = await errors.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            said.Append(buffer, 0, Math.Min(read, MaxErrorLength - said.Length));
        }
        return string.Join(": ", said.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    private static void Stop(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // It ended meanwhile.
        }
    }

    /// <summary>A program by its path, or by its name in the folders of <c>PATH</c>; null when it isn't there.</summary>
    private static string? Find(string? program)
    {
        if (string.IsNullOrWhiteSpace(program))
        {
            return null;
        }
        string[] names = OperatingSystem.IsWindows() && !Path.HasExtension(program) ? [program + ".exe"] : [program];
        var folders = Path.GetFileName(program) == program
            ? (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            : [""];
        return folders.SelectMany(folder => names.Select(name => Path.GetFullPath(Path.Combine(folder, name)))).FirstOrDefault(File.Exists);
    }
}

/// <summary>Startup: says which programs are missing, once, so that icons in the library have an explanation.</summary>
internal sealed partial class ThumbnailStartup(ProgramThumbnailer thumbnailer, ILogger<ThumbnailStartup> logger) : IAroniaStartupTask
{
    public Task RunAsync(CancellationToken cancellationToken)
    {
        foreach (var program in thumbnailer.Missing)
        {
            LogMissing(logger, program, ThumbnailOptions.Section);
        }
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Program} wasn't found, so its files have no thumbnails in the media library. Install it (ffmpeg makes them of videos, pdftoppm from poppler-utils of PDFs), or set where it is under {Section}; an empty value there turns it off")]
    private static partial void LogMissing(ILogger logger, string program, string section);
}

public static class ThumbnailsBuilderExtensions
{
    /// <summary>
    /// Shows PDFs and videos with thumbnails in the media library (docs/spec/10-platform.md#media), made by the system's pdftoppm and
    /// ffmpeg: <c>Aronia:Media:Thumbnails</c> from configuration, then <paramref name="configure"/>. Needs an image processor
    /// (<c>UseNetVips()</c>) too, which makes the sizes.
    /// </summary>
    public static AroniaBuilder UseThumbnails(this AroniaBuilder builder, Action<ThumbnailOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var options = builder.Services.AddOptions<ThumbnailOptions>().BindConfiguration(ThumbnailOptions.Section).ValidateOnStart();
        if (configure is not null)
        {
            options.Configure(configure);
        }
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<ThumbnailOptions>, ThumbnailOptionsValidator>());
        builder.Services.TryAddSingleton(sp => new ProgramThumbnailer(sp.GetRequiredService<IOptions<ThumbnailOptions>>().Value));
        builder.Services.AddSingleton<IThumbnailer>(sp => sp.GetRequiredService<ProgramThumbnailer>());
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IAroniaStartupTask, ThumbnailStartup>());
        return builder;
    }
}
