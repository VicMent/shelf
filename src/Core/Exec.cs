using System.Diagnostics;
using System.Text;

namespace Shelf;

public record ExecResult(int Code, string Out, string Err)
{
    public bool Ok => Code == 0;
    public string Text => Out.Trim();
    public string[] Items => Out.Split('\0', StringSplitOptions.RemoveEmptyEntries);
    public string[] Lines => Out.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

public static class Exec
{
    static readonly UTF8Encoding Utf8 = new(false);

    public static async Task<ExecResult> Run(string exe, string dir, IEnumerable<string> args, string? input = null,
        IDictionary<string, string>? env = null, Action<string>? onError = null, CancellationToken ct = default)
    {
        var info = new ProcessStartInfo(exe)
        {
            WorkingDirectory = dir, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = Utf8, StandardOutputEncoding = Utf8, StandardErrorEncoding = Utf8,
        };
        foreach (var a in args) info.ArgumentList.Add(a);
        foreach (var name in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE" }) info.Environment.Remove(name);
        foreach (var (k, v) in env ?? new Dictionary<string, string>()) info.Environment[k] = v;

        using var p = Process.Start(info) ?? throw new ShelfException($"Couldn't start {exe}.");
        using var stop = ct.Register(() => { try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } });
        var output = Read(p.StandardOutput, null);
        var error = Read(p.StandardError, onError);
        try
        {
            if (input != null) await p.StandardInput.WriteAsync(input);
            p.StandardInput.Close();
        }
        catch (IOException) { } // the program ended early; its exit code tells why
        await p.WaitForExitAsync(CancellationToken.None);
        ct.ThrowIfCancellationRequested();
        return new(p.ExitCode, await output, await error);
    }

    static async Task<string> Read(StreamReader reader, Action<string>? onText)
    {
        var all = new StringBuilder();
        var chunk = new char[1024];
        for (int n; (n = await reader.ReadAsync(chunk)) > 0;)
        {
            var text = new string(chunk, 0, n);
            all.Append(text);
            onText?.Invoke(text);
        }
        return all.ToString();
    }
}
