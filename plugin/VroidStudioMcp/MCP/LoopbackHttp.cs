using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace VroidStudioMcp;

public sealed class HttpRequestData
{
    public string Method;
    public string Target;
    public string Host;
    public string Body = "";
    public IPAddress Remote;
    public Dictionary<string, string> Headers = new(StringComparer.OrdinalIgnoreCase);

    public string Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;
}

public sealed class HttpProtocolException : Exception
{
    public int Status { get; }
    public HttpProtocolException(int status, string message) : base(message) { Status = status; }
}

public static class LoopbackHttp
{
    public const int MaxHeaderBytes = 16 * 1024;
    public const int MaxBodyBytes = 8 * 1024 * 1024;
    public const int ReadTimeoutMilliseconds = 5000;
    public const int RequestDeadlineMilliseconds = 10000;

    public static HttpRequestData Read(TcpClient client)
    {
        var stream = client.GetStream();
        stream.ReadTimeout = ReadTimeoutMilliseconds;
        stream.WriteTimeout = ReadTimeoutMilliseconds;
        var deadline = DateTime.UtcNow.AddMilliseconds(RequestDeadlineMilliseconds);
        var request = new HttpRequestData { Remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address };
        var headerText = ReadHeaderBlock(stream, deadline);
        var lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
        var requestLine = lines[0].Split(' ');
        if (requestLine.Length != 3 || !requestLine[2].StartsWith("HTTP/", StringComparison.Ordinal))
            throw new HttpProtocolException(400, "malformed request line");
        request.Method = requestLine[0];
        request.Target = requestLine[1];
        for (int i = 1; i < lines.Length; i++)
        {
            if (lines[i].Length == 0) continue;
            var colon = lines[i].IndexOf(':');
            if (colon <= 0) throw new HttpProtocolException(400, "malformed header");
            var headerName = lines[i].Substring(0, colon).Trim();
            if (request.Headers.ContainsKey(headerName)) throw new HttpProtocolException(400, "duplicate header " + headerName);
            request.Headers[headerName] = lines[i].Substring(colon + 1).Trim();
        }
        request.Host = HostName(request.Header("Host"));
        request.Body = ReadBody(stream, request, deadline);
        return request;
    }

    public static void Write(TcpClient client, int status, string contentType, string body, IDictionary<string, string> extraHeaders = null)
    {
        var payload = body == null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(body);
        var head = new StringBuilder();
        head.Append("HTTP/1.1 ").Append(status).Append(' ').Append(Reason(status)).Append("\r\n");
        if (contentType != null) head.Append("Content-Type: ").Append(contentType).Append("\r\n");
        head.Append("Content-Length: ").Append(payload.Length).Append("\r\n");
        head.Append("Connection: close\r\n");
        if (extraHeaders != null)
            foreach (var pair in extraHeaders) head.Append(pair.Key).Append(": ").Append(pair.Value).Append("\r\n");
        head.Append("\r\n");
        var stream = client.GetStream();
        var headBytes = Encoding.ASCII.GetBytes(head.ToString());
        stream.Write(headBytes, 0, headBytes.Length);
        stream.Write(payload, 0, payload.Length);
        stream.Flush();
    }

    public static string HostName(string hostHeader)
    {
        if (string.IsNullOrEmpty(hostHeader)) return null;
        if (hostHeader.StartsWith("[", StringComparison.Ordinal))
        {
            var close = hostHeader.IndexOf(']');
            return close > 0 ? hostHeader.Substring(1, close - 1) : null;
        }
        var colon = hostHeader.LastIndexOf(':');
        return colon >= 0 ? hostHeader.Substring(0, colon) : hostHeader;
    }

    private static string ReadHeaderBlock(NetworkStream stream, DateTime deadline)
    {
        var buffer = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            if (DateTime.UtcNow > deadline) throw new HttpProtocolException(408, "request was not completed in time");
            if (stream.Read(one, 0, 1) == 0) throw new HttpProtocolException(400, "connection closed before the headers ended");
            buffer.Add(one[0]);
            if (buffer.Count > MaxHeaderBytes) throw new HttpProtocolException(431, "headers too large");
            var n = buffer.Count;
            if (one[0] == '\n' && (n < 2 || buffer[n - 2] != '\r')) throw new HttpProtocolException(400, "bare line feed in the request head");
            if (n >= 4 && buffer[n - 4] == '\r' && buffer[n - 3] == '\n' && buffer[n - 2] == '\r' && buffer[n - 1] == '\n')
                return Encoding.ASCII.GetString(buffer.ToArray(), 0, n - 4);
        }
    }

    private static string ReadBody(NetworkStream stream, HttpRequestData request, DateTime deadline)
    {
        var lengthText = request.Header("Content-Length");
        if (request.Header("Transfer-Encoding") != null) throw new HttpProtocolException(411, "chunked request bodies are not supported");
        if (lengthText == null) return "";
        if (lengthText.Length == 0 || !lengthText.All(c => c >= '0' && c <= '9') || !int.TryParse(lengthText, out var length)) throw new HttpProtocolException(400, "bad Content-Length");
        if (length > MaxBodyBytes) throw new HttpProtocolException(413, "request body too large");
        if (string.Equals(request.Header("Expect"), "100-continue", StringComparison.OrdinalIgnoreCase))
        {
            var cont = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
            stream.Write(cont, 0, cont.Length);
        }
        var body = new byte[length];
        int read = 0;
        while (read < length)
        {
            if (DateTime.UtcNow > deadline) throw new HttpProtocolException(408, "request was not completed in time");
            var got = stream.Read(body, read, length - read);
            if (got == 0) throw new HttpProtocolException(400, "connection closed before the body ended");
            read += got;
        }
        return Encoding.UTF8.GetString(body);
    }

    private static string Reason(int status) => status switch
    {
        200 => "OK",
        202 => "Accepted",
        204 => "No Content",
        400 => "Bad Request",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        408 => "Request Timeout",
        411 => "Length Required",
        413 => "Payload Too Large",
        431 => "Request Header Fields Too Large",
        _ => "Error",
    };
}
