using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Beta;
using Anthropic.Models.Beta.Messages;

namespace DynamicIsland;

// Модель, которую можно выбрать в чате
public record ChatModel(
    string Id,              // идентификатор для API
    string Title,           // название в меню
    string Hint,            // короткое пояснение
    bool SupportsFallback); // есть ли у модели запасная на случай отказа

public class ChatService : IDisposable
{
    public static readonly ChatModel[] Models =
    {
        new("claude-haiku-5-5", "Haiku 5.5", "быстрая", false),
        new("claude-sonnet-5-5", "Sonnet 5.5", "сбалансированная", true),
        new("claude-opus-5-5", "Opus 5.5", "самая умная", true),
    };

    public const string DefaultModelId = "claude-haiku-5-5";

    private const int MaxHistoryMessages = 12; // чётное число: храним пары «вопрос + ответ»

    // Инструкция для модели: как отвечать
    private const string SystemPrompt =
        "Ты — Claude, ассистент в маленьком окошке на ноутбуке. " +
        "Отвечай коротко (1–4 предложения), на языке пользователя, без Markdown-разметки.";

    // Клиент сам находит ключ: переменная ANTHROPIC_API_KEY или вход через «ant auth login»
    private AnthropicClient? _client;

    // История переписки: роль ("user" / "assistant") и текст
    private List<(string Role, string Text)> _history = new();

    private CancellationTokenSource? _current; // идущий сейчас ответ (чтобы его можно было прервать)

    public string ModelId { get; set; } = DefaultModelId;

    public static ChatModel FindModel(string id) =>
        Models.FirstOrDefault(m => m.Id == id) ?? Models[0];

    // Новый диалог: прерываем текущий ответ и забываем историю
    public void ResetConversation()
    {
        _current?.Cancel();
        _current = null;  // отменили сами — это не тайм-аут
        _history = new(); // идущий запрос (если есть) допишет в старый список, который уже не нужен
    }

    // Отправить вопрос и получать ответ по кусочкам.
    // onText вызывается с полным текстом ответа на текущий момент (в потоке интерфейса).
    // Возвращает (получилось ли, итоговый текст или сообщение об ошибке)
    public async Task<(bool Ok, string Text)> AskStreamingAsync(string userText, Action<string> onText)
    {
        _current?.Cancel();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        _current = cts;

        var history = _history; // если во время ответа нажмут «Новый чат», историю не трогаем
        history.Add(("user", userText));
        int myGeneration = history.Count;

        var model = FindModel(ModelId);

        try
        {
            _client ??= new AnthropicClient();

            var parameters = new MessageCreateParams
            {
                Model = model.Id,
                MaxTokens = 16000,
                System = SystemPrompt,
                // Для коротких ответов в чате глубокое размышление не нужно: так быстрее и дешевле
                OutputConfig = new BetaOutputConfig { Effort = Effort.Low },
                Messages = history.Select(m => m.Role == "user"
                    ? (BetaMessageParam)new BetaUserMessageParam { Content = m.Text }
                    : new BetaAssistantMessageParam { Content = m.Text }).ToList(),
            };

            // Если модель откажется отвечать по соображениям безопасности, API сам передаст
            // вопрос запасной модели в том же запросе (у Haiku такой возможности нет)
            if (model.SupportsFallback)
            {
                parameters = parameters with
                {
                    Betas = [AnthropicBeta.ServerSideFallback2026_07_01],
                    Fallbacks = new Default(),
                };
            }

            var text = new StringBuilder();
            string? stopReason = null;

            await foreach (var ev in _client.Beta.Messages.CreateStreaming(parameters, cts.Token))
            {
                if (ev.TryPickContentBlockStart(out var start) && start.ContentBlock.TryPickBetaFallback(out _))
                {
                    // Запасная модель начала отвечать заново: прежний кусок ответа больше не нужен
                    text.Clear();
                    onText("");
                }
                else if (ev.TryPickContentBlockDelta(out var delta) && delta.Delta.TryPickText(out var piece))
                {
                    text.Append(piece.Text);
                    onText(text.ToString());
                }
                else if (ev.TryPickDelta(out var messageDelta) && messageDelta.Delta.StopReason is { } reason)
                {
                    stopReason = reason.Raw();
                }
            }

            string answer = text.ToString().Trim();

            if (stopReason == "refusal")
            {
                UndoLastQuestion(history, myGeneration);
                return (false, "Claude не может ответить на этот вопрос.");
            }

            if (answer.Length == 0)
            {
                UndoLastQuestion(history, myGeneration);
                return (false, "Пустой ответ. Попробуйте ещё раз.");
            }

            history.Add(("assistant", answer));

            // Храним только последние сообщения (удаляем парами, чтобы история начиналась с вопроса)
            while (history.Count > MaxHistoryMessages)
                history.RemoveRange(0, 2);

            return (true, answer);
        }
        catch (OperationCanceledException)
        {
            UndoLastQuestion(history, myGeneration);
            return (false, cts.IsCancellationRequested && _current != cts
                ? ""                                          // прервали сами (новый вопрос или новый чат)
                : "Время ожидания вышло. Попробуйте ещё раз.");
        }
        catch (Exception ex)
        {
            UndoLastQuestion(history, myGeneration);
            return (false, DescribeError(ex));
        }
        finally
        {
            if (_current == cts) _current = null;
        }
    }

    // Если запрос не удался, убираем вопрос из истории, чтобы реплики по-прежнему чередовались
    private static void UndoLastQuestion(List<(string Role, string Text)> history, int generation)
    {
        if (history.Count == generation && history[^1].Role == "user")
            history.RemoveAt(history.Count - 1);
    }

    // Понятное сообщение вместо «сырой» ошибки
    private static string DescribeError(Exception ex) => ex switch
    {
        AnthropicUnauthorizedException =>
            "Неверный API-ключ. Проверьте ANTHROPIC_API_KEY или войдите: ant auth login.",
        AnthropicForbiddenException => "У этого ключа нет доступа к выбранной модели.",
        AnthropicRateLimitException => "Слишком много запросов. Подождите немного.",
        Anthropic5xxException => "Сервер сейчас недоступен. Попробуйте позже.",
        AnthropicApiException api => "Ошибка: " + api.Message,
        System.Net.Http.HttpRequestException => "Нет связи с сервером. Проверьте интернет.",
        _ when ex.Message.Contains("API key", StringComparison.OrdinalIgnoreCase) ||
               ex.Message.Contains("credential", StringComparison.OrdinalIgnoreCase) =>
            "Не найден ключ API. Задайте ANTHROPIC_API_KEY или войдите: ant auth login.",
        _ => "Ошибка: " + ex.Message
    };

    public void Dispose()
    {
        _current?.Cancel();
        _client?.Dispose();
    }
}
