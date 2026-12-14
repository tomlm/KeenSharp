// Pattern #6 in idiomatic C#: a fluent builder whose steps return 'this', and a Build that hands the rented body to the
// request. Nothing marks Build as the end of the builder: calling Build twice, or a step after Build, compiles and gives
// two requests the same pooled array. The request must be disposed to return the body. Compare Keen/Builder.ks, where
// [ConsumesThis] makes reuse after Build an error and the request's body is dropped for you.
using System;
using System.Buffers;

namespace Keen.Samples.CSharp;

/// <summary>A request: returns its body to ArrayPool when disposed.</summary>
public sealed class Request : IDisposable
{
    private byte[]? _body;

    public Request(string url, byte[]? body, int bodyLength, int headers)
    {
        Url = url;
        _body = body;
        BodyLength = bodyLength;
        Headers = headers;
    }

    public string Url { get; }

    public int BodyLength { get; }

    public int Headers { get; }

    public void Dispose()
    {
        if (_body is null)
        {
            return;                 // guard against returning twice
        }

        ArrayPool<byte>.Shared.Return(_body);
        _body = null;
    }
}

public sealed class RequestBuilder
{
    private string _url = string.Empty;
    private byte[]? _body;
    private int _bodyLength;
    private int _headers;

    public RequestBuilder Url(string url)
    {
        _url = url;
        return this;
    }

    public RequestBuilder Header(string name)
    {
        _headers++;
        return this;
    }

    public RequestBuilder Body(int length)
    {
        if (_body is not null)
        {
            ArrayPool<byte>.Shared.Return(_body);   // a second Body call replaces the first
        }

        _body = ArrayPool<byte>.Shared.Rent(length);
        _body.AsSpan(0, length).Clear();
        _bodyLength = length;
        return this;
    }

    // Hands the body to the request and clears it here, so a second Build can't share it. Using the builder afterwards
    // still compiles; it just builds a request with no body.
    public Request Build()
    {
        var request = new Request(_url, _body, _bodyLength, _headers);
        _body = null;
        _bodyLength = 0;
        return request;
    }
}

public static class BuilderSample
{
    public static void Run()
    {
        Console.WriteLine("#6 consuming builder: the steps return the builder; Build consumes it");
        using var request = new RequestBuilder().Url("https://example.com/").Header("Accept").Header("Host").Body(32).Build();
        Console.WriteLine($"  {request.Url}: {request.Headers} headers, {request.BodyLength}-byte body");

        var builder = new RequestBuilder();
        builder.Url("https://example.com/later");
        builder.Header("Accept");
        using var later = builder.Build();          // 'builder.Header(...)' after this still compiles
        Console.WriteLine($"  {later.Url}: {later.Headers} headers, {later.BodyLength}-byte body");
    }
}
