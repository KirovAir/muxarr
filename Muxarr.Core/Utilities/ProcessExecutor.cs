using System.Diagnostics;
using System.Text;

namespace Muxarr.Core.Utilities;

public class ProcessExecutor
{
    public static async Task<ProcessJsonResult<T>> ExecuteJsonProcessAsync<T>(string fileName, string? arguments = null,
        TimeSpan? timeout = null, Action<string, bool>? onOutputLine = null)
    {
        var result = await ExecuteProcessAsync(fileName, arguments, timeout, onOutputLine);
        var json = new ProcessJsonResult<T>(result);

        if (!result.Success || string.IsNullOrEmpty(result.Output))
        {
            return json;
        }

        try
        {
            var res = JsonHelper.Deserialize<T>(result.Output);
            json.Result = res;
        }
        catch (Exception e)
        {
            result.Error = e.ToString();
        }

        return json;
    }

    public static async Task<ProcessResult> ExecuteProcessAsync(string fileName,
        string? arguments = null,
        TimeSpan? timeout = null,
        Action<string, bool>? onOutputLine = null,
        IReadOnlyList<string>? argumentList = null,
        IReadOnlyDictionary<string, string>? environment = null,
        CancellationToken cancel = default)
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = argumentList == null ? arguments : null,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        const string compatLocale = "C.UTF-8";
        process.StartInfo.EnvironmentVariables["LANG"] = compatLocale;
        process.StartInfo.EnvironmentVariables["LC_ALL"] = compatLocale;

        // ArgumentList passes each value as-is, with no quoting to get wrong.
        foreach (var argument in argumentList ?? [])
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        foreach (var (key, value) in environment ?? new Dictionary<string, string>())
        {
            process.StartInfo.EnvironmentVariables[key] = value;
        }

        timeout ??= TimeSpan.FromSeconds(30);

        var outputBuilder = new StringBuilder();
        var errorBuilder = new StringBuilder();

        process.OutputDataReceived += (sender, e) =>
        {
            if (e.Data == null)
            {
                return;
            }

            outputBuilder.AppendLine(e.Data);
            onOutputLine?.Invoke(e.Data, false);
        };
        process.ErrorDataReceived += (sender, e) =>
        {
            if (e.Data == null)
            {
                return;
            }

            errorBuilder.AppendLine(e.Data);
            onOutputLine?.Invoke(e.Data, true);
        };

        process.Start();
        ProcessLedger.Add(process);
        try
        {
            // The caller reads the token itself once the process is gone.
            await using var stop = cancel.Register(() =>
            {
                try
                {
                    process.Kill(true);
                }
                catch (Exception)
                {
                    // It had already ended.
                }
            });

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var cts = new CancellationTokenSource();

            var timeoutTask = Task.Delay(timeout.Value, cts.Token);
            var processTask = process.WaitForExitAsync(cts.Token);

            var completedTask = await Task.WhenAny(processTask, timeoutTask);
            var timedOut = completedTask == timeoutTask;

            if (timedOut)
            {
                process.Kill(true);
            }

            await process.WaitForExitAsync(cts.Token);

            await cts.CancelAsync(); // Cancel possible leftover timeoutTask.

            var exitCode = timedOut ? -1 : process.ExitCode;
            return new ProcessResult
            {
                Output = outputBuilder.ToString(),
                Error = errorBuilder.ToString(),
                TimedOut = timedOut,
                ExitCode = exitCode
            };
        }
        finally
        {
            ProcessLedger.Remove(process.Id);
        }
    }
}

public class ProcessResult
{
    public string? Output { get; set; }
    public string? Error { get; set; }
    public bool TimedOut { get; set; }
    public int ExitCode { get; set; }

    public bool Success => ExitCode == 0;
}

public class ProcessJsonResult<T> : ProcessResult
{
    public ProcessJsonResult(ProcessResult result)
    {
        Output = result.Output;
        Error = result.Error;
        TimedOut = result.TimedOut;
        ExitCode = result.ExitCode;
    }

    public T? Result { get; set; }
}
