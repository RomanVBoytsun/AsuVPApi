using System.Net;

namespace AsuVPApi.Errors;

public sealed class ApiException : Exception
{
    public HttpStatusCode StatusCode { get; }
    public string Method { get; }
    public string Path { get; }
    public string? ResponseBody { get; }

    public ApiException(
        string message,
        HttpStatusCode statusCode,
        string method,
        string path,
        string? responseBody = null,
        Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Method = method;
        Path = path;
        ResponseBody = responseBody;
    }

    public static ApiException FromResponse(HttpResponseMessage response, string? body)
    {
        var method = response.RequestMessage?.Method.Method ?? "HTTP";
        var path = response.RequestMessage?.RequestUri?.ToString() ?? string.Empty;
        return new ApiException(
            $"{method} {path} failed: {(int)response.StatusCode} {response.ReasonPhrase}",
            response.StatusCode,
            method,
            path,
            body);
    }
}