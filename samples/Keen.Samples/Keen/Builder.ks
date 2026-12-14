// Pattern #6, consuming builder. Build is marked [ConsumesThis] (Patina's attribute): it takes ownership of its
// receiver, moves the body out with 'take', and the builder drops when Build returns. The steps (Url, Header, Body)
// are plain methods that return 'this'; the compiler marks them [ReturnsThis], so the result carries the receiver's
// ownership: on a temporary ('new RequestBuilder().Url(...)') the chain owns the builder and hands it to Build, and on
// a variable ('b.Url(...)') it is only a borrow of 'b'. The call site needs no 'move': after 'var r = b.Build();',
// using 'b' is an error (Patina's PAT002, at the .ks line), so the reuse bug the C# version allows can't compile.
using System;
using KeenSharp;
using Patina;

namespace Keen.Samples;

/// <summary>A request: owns its body.</summary>
public struct Request
{
    private readonly string _url;
    private Lease<byte> _body;
    private readonly int _headers;

    public Request(string url, Lease<byte> body, int headers)
    {
        _url = url;
        _body = move body;
        _headers = headers;
    }

    public string Url => _url;

    public int BodyLength => _body.Length;

    public int Headers => _headers;
}

public class RequestBuilder
{
    private string _url = string.Empty;
    private Lease<byte> _body;          // owned: dropped with the builder unless Build moves it out
    private int _headers;

    // 'url' by value, not 'in string': the builder keeps it.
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
        _body = Lease<byte>.Rent(length);   // rented from ArrayPool<byte>.Shared; assigning drops any earlier body
        return this;
    }

    // Consumes the builder: the body moves into the request, and the builder drops when Build returns.
    [ConsumesThis] public Request Build() => new Request(_url, take _body, _headers);
}

public static class BuilderSample
{
    public static void Run()
    {
        Console.WriteLine("#6 consuming builder: the steps return the builder; Build consumes it");
        var request = new RequestBuilder().Url("https://example.com/").Header("Accept").Header("Host").Body(32).Build();
        Console.WriteLine($"  {request.Url}: {request.Headers} headers, {request.BodyLength}-byte body");

        var builder = new RequestBuilder();
        builder.Url("https://example.com/later");   // a borrow of 'builder', which still owns it
        builder.Header("Accept");
        var later = builder.Build();                // consumes 'builder': 'builder.Header(...)' here would not compile
        Console.WriteLine($"  {later.Url}: {later.Headers} headers, {later.BodyLength}-byte body");
    }
}
