using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace DynamicIsland;

public class ChatService : IDisposable
{
    // Модель можно сменить на другую, например "claude-sonnet-5-5"
    private const string Model = "claude-haiku-5-5";
    private const string Endpoint = "https://api.anthropic.com/v1/messages";
    private const int MaxHistoryMessages = 12; // чётное число: храним пары «вопрос + ответ»

    // Инструкция для модели: как отвечать
    private const string SystemPrompt =
        "Ты — Claude, ассистент в маленьком окошке на ноутбуке. " +
        "Отвечай коротко (1–4 предложения), на языке пользователя, без Markdown-разметки.";

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(60) };

    // Ключ берём из переменной окружения: в коде его быть не должно
    private readonly string? _apiKey = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");

    // История переписки: роль ("user" / "assistant") и текст
    private readonly List<(string Role, string Text)> _history = new();

    public bool HasKey => !string.IsNullOrWhiteSpace(_apiKey);

    public void ResetConversation() => _history.Clear();

    // Отправить вопрос. Возвращает (получилось ли, текст ответа или сообщение об ошибке)
    public async Task<(bool Ok, string Text)> AskAsync(string userText)
    {
        _history.Add(("user", userText));

        try
        {
            var request = new
            {
                model = Model,
                max_tokens = 400,
                system = SystemPrompt,
                messages = _history.Select(m => new { role = m.Role, content = m.Text }).ToList()
            };

            using var message = new HttpRequestMessage(HttpMethod.Post, Endpoint)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(request), Encoding.UTF8, "application/json")
            };
            message.Headers.Add("x-api-key", _apiKey);
            message.Headers.Add("anthropic-version", "2023-06-01");

            using var response = await _http.SendAsync(message);
            string body = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                UndoLastQuestion();
                return (false, DescribeError((int)response.StatusCode, body));
            }

            string answer = ExtractText(body);
            if (answer.Length == 0)
            {
                UndoLastQuestion();
                return (false, "Пустой ответ. Попробуйте ещё раз.");
            }

            _history.Add(("assistant", answer));

            // Храним только последние сообщения (удаляем парами, чтобы история начиналась с вопроса)
            while (_history.Count > MaxHistoryMessages)
                _history.RemoveRange(0, 2);

            return (true, answer);
        }
        catch (TaskCanceledException)
        {
            UndoLastQuestion();
            return (false, "Время ожидания вышло. Попробуйте ещё раз.");
        }
        catch (HttpRequestException)
        {
            UndoLastQuestion();
            return (false, "Нет связи с сервером. Проверьте интернет.");
        }
        catch (Exception ex)
        {
            UndoLastQuestion();
            return (false, "Ошибка: " + ex.Message);
        }
    }

    // Если запрос не удался, убираем вопрос из истории, чтобы реплики по-прежнему чередовались
    private void UndoLastQuestion()
    {
        if (_history.Count > 0 && _history[^1].Role == "user")
            _history.RemoveAt(_history.Count - 1);
    }

    // Ответ приходит как список блоков; нам нужны текстовые
    private static string ExtractText(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var sb = new StringBuilder();

        foreach (var block in doc.RootElement.GetProperty("content").EnumerateArray())
        {
            if (block.TryGetProperty("type", out var type) && type.GetString() == "text" &&
                block.TryGetProperty("text", out var text))
            {
                sb.Append(text.GetString());
            }
        }

        return sb.ToString().Trim();
    }

    // Понятное сообщение вместо «сырой» ошибки сервера
    private static string DescribeError(int status, string body)
    {
        string details = "";

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var error) &&
                error.TryGetProperty("message", out var msg))
            {
                details = msg.GetString() ?? "";
            }
        }
        catch
        {
            // тело ответа не похоже на JSON: оставляем пустым
        }

        return status switch
        {
            401 => "Неверный API-ключ. Проверьте переменную ANTHROPIC_API_KEY.",
            403 => "У этого ключа нет доступа.",
            429 => "Слишком много запросов. Подождите немного.",
            >= 500 => "Сервер сейчас недоступен. Попробуйте позже.",
            _ => $"Ошибка {status}: {details}"
        };
    }

    public void Dispose() => _http.Dispose();
}