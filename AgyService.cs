using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DynamicIsland;

// Чат через локальный Antigravity CLI (agy.exe) в режиме потокового JSON.
// Использует текущую авторизацию пользователя в agy — отдельный API-ключ не требуется.
public sealed class AgyService : IDisposable
{
    private const string FirstTurnHint =
        "(Инструкция: ты ассистент в маленьком окне на экране. " +
        "Отвечай коротко — 1–4 предложения, на языке пользователя, " +
        "без Markdown-разметки и без запуска инструментов или изменения файлов, " +
        "если пользователь прямо об этом не просит.)\n\n";

    private string? _conversationId;
    private int _sessionVersion;
    private CancellationTokenSource? _current;

    public static bool IsAvailable => FindExecutable() != null;

    public static string? FindExecutable()
    {
        string localPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "agy", "bin", "agy.exe");
        if (File.Exists(localPath)) return localPath;

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv)) return null;

        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string candidate = Path.Combine(dir.Trim(), "agy.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch
            {
                // Некорректная запись в PATH — пропускаем
            }
        }

        return null;
    }

    public void ResetConversation()
    {
        _sessionVersion++;
        _conversationId = null;

        var cts = _current;
        _current = null;
        cts?.Cancel();
    }

    public async Task<(bool Ok, string Text)> AskStreamingAsync(
        string userText, string modelId, Action<string> onText)
    {
        string? exePath = FindExecutable();
        if (exePath == null)
        {
            return (false, "Не найден agy.exe. Установите Antigravity CLI или выберите модель Claude.");
        }

        _current?.Cancel();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        _current = cts;

        int sessionVersion = _sessionVersion;
        string? conversationId = _conversationId;
        string prompt = conversationId == null ? FirstTurnHint + userText : userText;

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        psi.ArgumentList.Add("--disable-slash-commands");
        psi.ArgumentList.Add("--output-format");
        psi.ArgumentList.Add("stream-json");
        psi.ArgumentList.Add("--model");
        psi.ArgumentList.Add(modelId);
        if (!string.IsNullOrEmpty(conversationId))
        {
            psi.ArgumentList.Add("--conversation");
            psi.ArgumentList.Add(conversationId);
        }
        psi.ArgumentList.Add("-p=" + prompt);

        Process? process = null;
        try
        {
            process = Process.Start(psi);
            if (process == null) return (false, "Не удалось запустить agy.exe.");

            process.StandardInput.Close();

            using var killRegistration = cts.Token.Register(() => TryKillProcess(process));

            Task<string> stderrTask = process.StandardError.ReadToEndAsync();
            var text = new StringBuilder();
            string? returnedConversationId = conversationId;
            string? resultStatus = null;
            string? resultResponse = null;

            while (true)
            {
                string? line = await process.StandardOutput.ReadLineAsync(cts.Token);
                if (line == null) break;
                if (string.IsNullOrWhiteSpace(line) || line[0] != '{') continue;

                ParseStreamLine(
                    line,
                    text,
                    onText,
                    ref returnedConversationId,
                    ref resultStatus,
                    ref resultResponse);
            }

            await process.WaitForExitAsync(cts.Token);
            string stderr = (await stderrTask).Trim();

            string answer = text.ToString().Trim();
            if (answer.Length == 0 && !string.IsNullOrWhiteSpace(resultResponse))
                answer = resultResponse.Trim();

            if (process.ExitCode != 0 || (resultStatus != null && resultStatus != "SUCCESS"))
            {
                return (false, DescribeCliError(stderr, answer, process.ExitCode));
            }

            if (answer.Length == 0)
            {
                return (false, "Пустой ответ от agy. Попробуйте ещё раз.");
            }

            if (_sessionVersion == sessionVersion && !string.IsNullOrWhiteSpace(returnedConversationId))
                _conversationId = returnedConversationId;

            return (true, answer);
        }
        catch (OperationCanceledException)
        {
            return (false, cts.IsCancellationRequested && _current != cts
                ? "" // прервали сами (новый вопрос, смена модели или новый чат)
                : "Время ожидания ответа agy вышло. Попробуйте ещё раз.");
        }
        catch (Exception ex)
        {
            return (false, "Ошибка запуска agy: " + ex.Message);
        }
        finally
        {
            if (_current == cts) _current = null;
            process?.Dispose();
        }
    }

    private static void ParseStreamLine(
        string line,
        StringBuilder text,
        Action<string> onText,
        ref string? conversationId,
        ref string? resultStatus,
        ref string? resultResponse)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!root.TryGetProperty("event", out var evProp)) return;

            string? ev = evProp.GetString();

            if (root.TryGetProperty("conversation_id", out var topConv) &&
                topConv.ValueKind == JsonValueKind.String)
            {
                conversationId ??= topConv.GetString();
            }

            if (ev == "step_update" && root.TryGetProperty("step_update", out var step))
            {
                if (step.TryGetProperty("conversation_id", out var stepConv) &&
                    stepConv.ValueKind == JsonValueKind.String)
                {
                    conversationId ??= stepConv.GetString();
                }

                if (step.TryGetProperty("step_type", out var typeProp) &&
                    typeProp.GetString() == "agent_response" &&
                    step.TryGetProperty("text_delta", out var deltaProp) &&
                    deltaProp.ValueKind == JsonValueKind.String)
                {
                    string? delta = deltaProp.GetString();
                    if (!string.IsNullOrEmpty(delta))
                    {
                        text.Append(delta);
                        onText(text.ToString());
                    }
                }
            }
            else if (ev == "result" && root.TryGetProperty("result", out var res))
            {
                if (res.TryGetProperty("conversation_id", out var resConv) &&
                    resConv.ValueKind == JsonValueKind.String)
                {
                    conversationId = resConv.GetString() ?? conversationId;
                }
                if (res.TryGetProperty("status", out var statusProp) &&
                    statusProp.ValueKind == JsonValueKind.String)
                {
                    resultStatus = statusProp.GetString();
                }
                if (res.TryGetProperty("response", out var respProp) &&
                    respProp.ValueKind == JsonValueKind.String)
                {
                    resultResponse = respProp.GetString();
                }
            }
        }
        catch (JsonException)
        {
            // Пропускаем не-JSON строки
        }
    }

    private static string DescribeCliError(string stderr, string partialAnswer, int exitCode)
    {
        string details = !string.IsNullOrWhiteSpace(stderr) ? stderr : partialAnswer;

        if (details.Contains("auth", StringComparison.OrdinalIgnoreCase) ||
            details.Contains("login", StringComparison.OrdinalIgnoreCase) ||
            details.Contains("unauthenticated", StringComparison.OrdinalIgnoreCase))
        {
            return "Нужно войти в Antigravity CLI: выполните в терминале «agy».";
        }

        if (!string.IsNullOrWhiteSpace(details))
        {
            string firstLine = details.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)[0];
            return "Ошибка agy: " + firstLine;
        }

        return $"agy завершился с кодом {exitCode}.";
    }

    private static void TryKillProcess(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Процесс уже завершился
        }
    }

    public void Dispose()
    {
        var cts = _current;
        _current = null;
        cts?.Cancel();
    }
}
