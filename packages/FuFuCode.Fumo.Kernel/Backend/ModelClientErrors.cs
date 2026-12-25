using System;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FuFuCode.Core.Backend;

/// <summary>
/// 模型客户端失败类别。用于把 HTTP 状态与 OpenAI 错误体映射为可判定的语义，
/// 而不是把所有失败都压成一条字符串。
/// </summary>
public enum ModelClientErrorKind
{
    /// <summary>无法分类的失败。</summary>
    Unknown,

    /// <summary>鉴权失败（HTTP 401 / 403）。</summary>
    Authentication,

    /// <summary>限流（HTTP 429）。</summary>
    RateLimited,

    /// <summary>服务端错误（HTTP 5xx）。</summary>
    ServerError,

    /// <summary>请求不合法（其余 4xx）。</summary>
    InvalidRequest,

    /// <summary>流内错误对象（SSE data 携带 error 字段）。</summary>
    StreamError,

    /// <summary>传输层失败（连接中断、DNS、超时等）。</summary>
    Transport,
}

/// <summary>
/// 模型请求失败的结构化异常：保留状态码、错误类别、OpenAI error.code/error.message 与原始错误体。
/// </summary>
public sealed class ModelClientException : Exception
{
    public ModelClientException(
        ModelClientErrorKind kind,
        string message,
        int? statusCode = null,
        string? errorCode = null,
        string? errorBody = null,
        Exception? innerException = null,
        TimeSpan? retryAfter = null)
        : base(message, innerException)
    {
        Kind = kind;
        StatusCode = statusCode;
        ErrorCode = errorCode;
        ErrorBody = errorBody;
        RetryAfter = retryAfter;
    }

    /// <summary>失败类别。</summary>
    public ModelClientErrorKind Kind { get; }

    /// <summary>HTTP 状态码；纯流内错误或无响应时为 null。</summary>
    public int? StatusCode { get; }

    /// <summary>OpenAI 错误体中的 error.code（存在时）。</summary>
    public string? ErrorCode { get; }

    /// <summary>原始错误响应体（已限长，便于诊断且不无限增长）。</summary>
    public string? ErrorBody { get; }

    /// <summary>上游通过 HTTP Retry-After 建议的重试等待时长（已封顶，无或无效时为 null）。</summary>
    public TimeSpan? RetryAfter { get; }

    /// <summary>是否为可重试类别（限流与服务端错误）。</summary>
    public bool IsRetryable => Kind is ModelClientErrorKind.RateLimited or ModelClientErrorKind.ServerError;
}

/// <summary>OpenAI 兼容错误映射：HTTP 状态码与标准 error 对象的统一解析入口。</summary>
public static class ModelClientErrorMapper
{
    /// <summary>错误体保留上限，避免把巨大响应体整段带进异常消息。</summary>
    public const int MaxErrorBodyLength = 2048;

    /// <summary>按 HTTP 状态码映射失败类别。</summary>
    public static ModelClientErrorKind KindFromStatus(int statusCode) => statusCode switch
    {
        401 or 403 => ModelClientErrorKind.Authentication,
        429 => ModelClientErrorKind.RateLimited,
        >= 500 => ModelClientErrorKind.ServerError,
        >= 400 => ModelClientErrorKind.InvalidRequest,
        _ => ModelClientErrorKind.Unknown,
    };

    /// <summary>解析 HTTP Retry-After 响应头（秒数或 HTTP 日期），无效或非正值返回 null，最高封顶 60 秒。</summary>
    public static TimeSpan? TryParseRetryAfter(HttpResponseHeaders? headers, DateTimeOffset? now = null)
    {
        var header = headers?.RetryAfter;
        if (header is null) return null;
        TimeSpan? delay = null;
        if (header.Delta is { } delta)
            delay = delta;
        else if (header.Date is { } date)
            delay = date - (now ?? DateTimeOffset.UtcNow);
        if (delay is not { } value || value <= TimeSpan.Zero) return null;
        var cap = TimeSpan.FromSeconds(60);
        return value > cap ? cap : value;
    }

    private static readonly Regex RetryAfterTextPattern = new(
        @"\b(?:try\s+again\s+in|retry\s+(?:after|in)|retry-after\s*[:=]?)\s*(?<val>\d+(?:\.\d+)?)\s*(?<unit>ms|milliseconds?|s|secs?|seconds?|m|mins?|minutes?)?\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>从上游错误文本提取显式建议等待时长（如 <c>try again in 60s</c>、<c>retry after 30 seconds</c>），最高封顶 60 秒。</summary>
    public static TimeSpan? TryParseRetryAfterFromText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var match = RetryAfterTextPattern.Match(text);
        if (!match.Success) return null;
        if (!double.TryParse(match.Groups["val"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
            value <= 0 || double.IsNaN(value) || double.IsInfinity(value))
            return null;
        var unit = match.Groups["unit"].Value.ToLowerInvariant();
        if (unit.Length == 0 && !match.Value.Contains("retry-after", StringComparison.OrdinalIgnoreCase))
            return null;
        var seconds = unit switch
        {
            "ms" or "millisecond" or "milliseconds" => value / 1000.0,
            "m" or "min" or "mins" or "minute" or "minutes" => value * 60.0,
            _ => value,
        };
        if (seconds <= 0) return null;
        var cap = 60.0;
        return TimeSpan.FromSeconds(Math.Min(seconds, cap));
    }

    /// <summary>按 HTTP 状态码与响应体构造结构化异常。</summary>
    public static ModelClientException FromStatus(HttpStatusCode statusCode, string? responseBody, TimeSpan? retryAfter = null)
    {
        var code = (int)statusCode;
        var kind = KindFromStatus(code);
        var body = Bound(responseBody);
        var (errorCode, errorMessage) = ParseErrorPayload(body);

        var reason = string.IsNullOrWhiteSpace(statusCode.ToString())
            ? $"HTTP {code}"
            : $"HTTP {code} {statusCode}";
        var detail = string.IsNullOrWhiteSpace(errorMessage)
            ? body
            : errorMessage;
        var message = string.IsNullOrWhiteSpace(detail)
            ? $"模型请求失败（{reason}）。"
            : $"模型请求失败（{reason}）：{detail}";

        var effectiveRetryAfter = retryAfter ?? TryParseRetryAfterFromText(detail);
        return new ModelClientException(kind, message, code, errorCode, body, retryAfter: effectiveRetryAfter);
    }

    /// <summary>从流内错误对象构造结构化异常（SSE data 中的 error 字段）。</summary>
    public static ModelClientException FromStreamError(JsonElement errorElement, int? statusCode = null)
    {
        var (errorCode, errorMessage) = ReadErrorElement(errorElement);
        var errorType = TryReadStringProperty(errorElement, "type");
        var body = Bound(errorElement.GetRawText());
        var detail = string.IsNullOrWhiteSpace(errorMessage) ? body : errorMessage;
        var message = string.IsNullOrWhiteSpace(detail)
            ? "模型流式响应返回错误对象。"
            : $"模型流式响应错误：{detail}";

        var effectiveStatus = statusCode ?? TryReadNestedStatus(errorElement);
        ModelClientErrorKind kind;
        if (effectiveStatus is { } status && KindFromStatus(status) != ModelClientErrorKind.Unknown)
        {
            kind = KindFromStatus(status);
        }
        else
        {
            kind = InferStreamErrorKind(errorCode, errorType, errorMessage, body, out var inferredStatus);
            effectiveStatus ??= inferredStatus;
        }
        var retryAfter = TryParseRetryAfterFromText(detail) ?? TryParseRetryAfterFromText(body);
        return new ModelClientException(kind, message, effectiveStatus, errorCode, body, retryAfter: retryAfter);
    }

    /// <summary>识别账号额度/周期配额/计费耗尽等长窗硬限制，区分于短时 RPM/并发限流，避免明知数分钟至数小时内必败仍盲目空转重试。</summary>
    internal static bool IsQuotaOrAllowanceExhaustedText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return text.Contains("usage limit has been reached", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("out of its allowance", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("not asked again before", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("insufficient_quota", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("exceeded your current quota", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("balance billing is disabled", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("redeem or upgrade a plan", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("credit balance is too low", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("out of credits", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsRateLimitText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (IsQuotaOrAllowanceExhaustedText(text)) return false;
        return text.Contains("rate_limit", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("rate-limit", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("too many requests", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("too_many_requests", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("error-1015", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("error 1015", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("queued the request", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("try again later", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("throttl", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("concurrency limit", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("too many concurrent", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("at capacity", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("server is busy", StringComparison.OrdinalIgnoreCase) ||
               TryParseRetryAfterFromText(text) is not null ||
               ContainsStatusCode(text, 429);
    }

    internal static bool ContainsStatusCode(string? text, int statusCode)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var code = statusCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var index = 0;
        while ((index = text.IndexOf(code, index, StringComparison.Ordinal)) >= 0)
        {
            var end = index + code.Length;
            var beforeOk = index == 0 || !char.IsAsciiDigit(text[index - 1]);
            var afterOk = end >= text.Length || !char.IsAsciiDigit(text[end]);
            if (beforeOk && afterOk && HasStatusPrefix(text, index))
                return true;
            index = end;
        }
        return false;
    }

    private static bool HasStatusPrefix(string text, int codeIndex)
    {
        var i = codeIndex - 1;
        while (i >= 0 && text[i] is ' ' or '\t' or ':' or '=' or '"' or '\'' or '(' or '[' or '/') i--;
        if (i < 0) return false;
        var end = i + 1;
        while (i >= 0 && (char.IsAsciiLetter(text[i]) || text[i] is '_' or '-')) i--;
        var token = text.AsSpan(i + 1, end - (i + 1));
        return token.Equals("http", StringComparison.OrdinalIgnoreCase) ||
               token.Equals("status", StringComparison.OrdinalIgnoreCase) ||
               token.Equals("status_code", StringComparison.OrdinalIgnoreCase) ||
               token.Equals("status-code", StringComparison.OrdinalIgnoreCase) ||
               token.Equals("code", StringComparison.OrdinalIgnoreCase) ||
               token.Equals("error", StringComparison.OrdinalIgnoreCase) ||
               token.Equals("upstream", StringComparison.OrdinalIgnoreCase);
    }

    private static ModelClientErrorKind InferStreamErrorKind(
        string? errorCode, string? errorType, string? errorMessage, string? body, out int? inferredStatus)
    {
        if (IsRateLimitText(errorCode) || IsRateLimitText(errorType) ||
            IsRateLimitText(errorMessage) || IsRateLimitText(body))
        {
            inferredStatus = 429;
            return ModelClientErrorKind.RateLimited;
        }

        if (TryInferServerErrorStatus(errorCode, errorType, errorMessage, body, out inferredStatus))
            return ModelClientErrorKind.ServerError;

        inferredStatus = null;
        return ModelClientErrorKind.StreamError;
    }

    private static bool TryInferServerErrorStatus(
        string? errorCode, string? errorType, string? errorMessage, string? body, out int? status)
    {
        ReadOnlySpan<int> serverCodes = [500, 502, 503, 504, 520, 521, 522, 523, 524, 529];
        foreach (var candidate in serverCodes)
        {
            if (ContainsStatusCode(errorMessage, candidate) || ContainsStatusCode(body, candidate))
            {
                status = candidate;
                return true;
            }
        }

        var tag = string.Join(' ', errorCode ?? "", errorType ?? "");
        if (tag.Contains("overloaded", StringComparison.OrdinalIgnoreCase))
        {
            status = 529;
            return true;
        }
        if (tag.Contains("server_error", StringComparison.OrdinalIgnoreCase) ||
            tag.Contains("internal_server_error", StringComparison.OrdinalIgnoreCase) ||
            tag.Equals("api_error", StringComparison.OrdinalIgnoreCase) ||
            tag.Contains("service_unavailable", StringComparison.OrdinalIgnoreCase) ||
            tag.Contains("bad_gateway", StringComparison.OrdinalIgnoreCase) ||
            tag.Contains("gateway_timeout", StringComparison.OrdinalIgnoreCase))
        {
            status = null;
            return true;
        }

        var text = string.Join(' ', errorMessage ?? "", body ?? "");
        if (text.Contains("overloaded", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("service unavailable", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("bad gateway", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("gateway timeout", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("internal server error", StringComparison.OrdinalIgnoreCase))
        {
            status = null;
            return true;
        }

        status = null;
        return false;
    }

    private static int? TryReadNestedStatus(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        if (element.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Number && status.TryGetInt32(out var s1))
            return s1;
        if (element.TryGetProperty("status_code", out var statusCode) && statusCode.ValueKind == JsonValueKind.Number && statusCode.TryGetInt32(out var s2))
            return s2;
        return null;
    }

    private static string? TryReadStringProperty(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var prop) &&
        prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    /// <summary>从 OpenAI 标准错误响应体提取 error.message（无则返回 null）。</summary>
    public static string? TryExtractErrorMessage(string? responseBody)
    {
        var (_, message) = ParseErrorPayload(responseBody);
        return message;
    }

    /// <summary>从任意异常构造传输层失败；已是结构化异常时原样返回。</summary>
    public static ModelClientException FromTransport(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (exception is ModelClientException mapped) return mapped;

        return new ModelClientException(
            ModelClientErrorKind.Transport,
            $"模型传输失败：{exception.Message}",
            innerException: exception);
    }

    private static (string? Code, string? Message) ParseErrorPayload(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return (null, null);

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, null);

            if (root.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.Object) return ReadErrorElement(error);
                if (error.ValueKind == JsonValueKind.String) return (null, error.GetString());
            }

            // 部分网关把 message/code 平铺在根节点。
            return ReadErrorElement(root);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    private static (string? Code, string? Message) ReadErrorElement(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String) return (null, element.GetString());
        if (element.ValueKind != JsonValueKind.Object) return (null, null);

        string? code = null;
        if (element.TryGetProperty("code", out var codeElement) && codeElement.ValueKind == JsonValueKind.String)
        {
            code = codeElement.GetString();
        }

        string? message = null;
        if (element.TryGetProperty("message", out var messageElement) && messageElement.ValueKind == JsonValueKind.String)
        {
            message = messageElement.GetString();
        }

        return (code, message);
    }

    private static string? Bound(string? body)
    {
        if (string.IsNullOrEmpty(body)) return body;
        return body.Length <= MaxErrorBodyLength ? body : body[..MaxErrorBodyLength] + "…";
    }
}
