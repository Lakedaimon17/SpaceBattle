using System.Diagnostics;
using System.Text;
using System.Text.Json;
using SpaceBattle.Lib;

namespace SpaceBattle.Agent;

internal sealed class LocalProgram
{
    private readonly string _file;
    private readonly string _source;
    private readonly ProcessStartInfo _start;

    private LocalProgram(string file, string source, ProcessStartInfo start)
    {
        _file = file;
        _source = source;
        _start = start;
    }

    internal static async Task<LocalProgram> VerifyAsync(string file, string language, string source,
        CancellationToken cancel)
    {
        var path = Path.GetFullPath(file);
        var start = (language, Path.GetExtension(path).ToLowerInvariant()) switch
        {
            ("python", ".py") => new ProcessStartInfo(OperatingSystem.IsWindows() ? "python" : "python3")
                { ArgumentList = { "-I", "-B", "-X", "utf8" } },
            ("javascript", ".js") => new ProcessStartInfo("node"),
            _ => throw new InvalidDataException("Expected a matching Python (.py) or JavaScript (.js) file.")
        };
        start.ArgumentList.Add(path);
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
        start.Environment.Clear();
        foreach (var key in new[] { "PATH", "SystemRoot", "TEMP", "TMP", "LANG" })
            if (Environment.GetEnvironmentVariable(key) is { } value) start.Environment[key] = value;
        var program = new LocalProgram(path, source, start);
        using var verified = await program.OpenVerifiedAsync(cancel);
        return program;
    }

    private async Task<StreamReader> OpenVerifiedAsync(CancellationToken cancel)
    {
        var reader = new StreamReader(_file, new UTF8Encoding(false, true));
        try
        {
            if (await reader.ReadToEndAsync(cancel) != _source)
                throw new InvalidDataException("The local file differs from the assigned version.");
            return reader;
        }
        catch
        {
            reader.Dispose();
            throw;
        }
    }

    internal async Task<byte[]> RunAsync(JsonElement state, JsonElement request, CancellationToken cancel)
    {
        // Keep the read handle open while the interpreter loads the verified local file.
        using var verified = await OpenVerifiedAsync(cancel);
        cancel.ThrowIfCancellationRequested();
        using var child = Process.Start(_start) ?? throw new InvalidOperationException();
        try
        {
            var bytes = new byte[JsonGameCodec.DefaultMaxBytes + 1];
            var output = child.StandardOutput.BaseStream.ReadAtLeastAsync(bytes, bytes.Length,
                throwOnEndOfStream: false, cancellationToken: cancel).AsTask();
            var drain = child.StandardError.BaseStream.CopyToAsync(Stream.Null, cancel);
            var input = JsonSerializer.SerializeToUtf8Bytes(new { state, request });
            await child.StandardInput.BaseStream.WriteAsync(input, cancel).AsTask().WaitAsync(cancel);
            child.StandardInput.Close();
            var length = await output.WaitAsync(cancel);
            if (length == bytes.Length) throw new InvalidDataException("Program reply is too large.");
            await child.WaitForExitAsync(cancel);
            await drain.WaitAsync(cancel);
            if (child.ExitCode != 0) throw new InvalidDataException("Program failed.");
            return bytes[..length];
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync();
            }
        }
    }
}
