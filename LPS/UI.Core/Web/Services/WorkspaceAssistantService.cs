using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using LPS.UI.Core.Web.Models;
using Microsoft.Extensions.Logging;

namespace LPS.UI.Core.Web.Services;

public sealed class WorkspaceAssistantService(HttpClient client, ILogger<WorkspaceAssistantService> diagnostics) : IWorkspaceAssistantService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public async Task<(int StatusCode, JsonElement Body)> AskAsync(AskWorkspaceAssistantRequest request, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        token.ThrowIfCancellationRequested();
        Validate(request);
        var payload = JsonSerializer.SerializeToUtf8Bytes(request with { Context = request.Context ?? [] }, JsonOptions);
        if (payload.Length > WorkspaceAssistantLimits.RequestBytes)
            throw new ArgumentException("The Ask LPS request must be no larger than 1 MiB.");

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        cancellation.CancelAfter(TimeSpan.FromSeconds(55));
        using var message = new HttpRequestMessage(HttpMethod.Post, "https://lpsload.io/docs-chat.php")
        {
            Content = new ByteArrayContent(payload)
        };
        message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        try
        {
            using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellation.Token);
            var status = (int)response.StatusCode;
            if (status != 200 && (status < 400 || status > 599))
                throw new HttpRequestException("Ask LPS returned an unexpected HTTP status.");
            if (response.Content.Headers.ContentLength > WorkspaceAssistantLimits.ResponseBytes)
                throw new HttpRequestException("Ask LPS returned an oversized response.");

            await using var stream = await response.Content.ReadAsStreamAsync(cancellation.Token);
            var buffer = new byte[WorkspaceAssistantLimits.ResponseBytes + 1];
            var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellation.Token);
            if (length > WorkspaceAssistantLimits.ResponseBytes)
                throw new HttpRequestException("Ask LPS returned an oversized response.");
            using var document = JsonDocument.Parse(buffer.AsMemory(0, length));
            var body = document.RootElement;
            if (body.ValueKind != JsonValueKind.Object || status == 200 &&
                (!body.TryGetProperty("answer", out var answer) || answer.ValueKind != JsonValueKind.String
                 || string.IsNullOrWhiteSpace(answer.GetString()) || answer.GetString()!.Length > 50000))
                throw new HttpRequestException("Ask LPS returned an invalid answer.");
            if (status != 200)
                diagnostics.LogWarning("Ask LPS returned HTTP {StatusCode}.", status);
            return (status, body.Clone());
        }
        catch (OperationCanceledException failure) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Ask LPS timed out.", failure);
        }
        catch (JsonException failure)
        {
            throw new HttpRequestException("Ask LPS returned an unreadable response.", failure);
        }
        catch (IOException failure)
        {
            throw new HttpRequestException("The Ask LPS response could not be read.", failure);
        }
    }

    private static void Validate(AskWorkspaceAssistantRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Question) || Encoding.UTF8.GetByteCount(request.Question) > WorkspaceAssistantLimits.QuestionBytes)
            throw new ArgumentException("Enter a question of up to 1,000 UTF-8 bytes.");
        var context = request.Context ?? [];
        if (context.Count > WorkspaceAssistantLimits.ContextMessages || context.Count % 2 != 0)
            throw new ArgumentException("The conversation context must contain up to 15 complete question/answer pairs.");
        var contextBytes = 0;
        for (var index = 0; index < context.Count; index++)
        {
            var message = context[index];
            var role = index % 2 == 0 ? "user" : "assistant";
            if (message == null || message.Role != role || string.IsNullOrWhiteSpace(message.Content))
                throw new ArgumentException("The conversation context must alternate user questions and assistant answers.");
            var bytes = Encoding.UTF8.GetByteCount(message.Content);
            contextBytes += bytes;
            if (bytes > (role == "user" ? WorkspaceAssistantLimits.QuestionBytes : 12000) || contextBytes > WorkspaceAssistantLimits.ContextBytes)
                throw new ArgumentException("The conversation context is too long.");
        }
        if (request.ResultFile is { } attachment)
        {
            if (string.IsNullOrWhiteSpace(attachment.Name) || Encoding.UTF8.GetByteCount(attachment.Name) > 200
                || attachment.Name.IndexOfAny(['/', '\\']) >= 0 || !attachment.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Choose a results filename ending in .json without a directory path.");
            if (attachment.Data.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)
                || JsonSerializer.SerializeToUtf8Bytes(attachment.Data, JsonOptions).Length > WorkspaceAssistantLimits.AttachmentBytes)
                throw new ArgumentException("Results attachments must contain a JSON object or array of up to 256 KiB.");
        }
    }
}
