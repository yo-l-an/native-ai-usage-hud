using System.Buffers;
using System.Text.Json;

namespace AiUsageHud.Core.Vendors.Anthropic;

/// <summary>Receives each token of a streamed JSON file; returns false to stop reading.</summary>
internal interface IJsonVisitor
{
    bool Visit(ref Utf8JsonReader reader);
}

/// <summary>
/// Reads a JSON file token by token through one small pooled buffer, so a 300 KB <c>.claude.json</c> costs 16 KB
/// of memory and stops at the property it needs, instead of a whole-file document.
/// </summary>
internal static class JsonStream
{
    private const int ChunkSize = 16 * 1024;

    private static readonly JsonReaderOptions Options = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    /// <summary>False when the file is missing, unreadable or malformed.</summary>
    public static bool Read<T>(string path, ref T visitor) where T : struct, IJsonVisitor
    {
        FileStream stream;
        try
        {
            // bufferSize 0: no FileStream buffer on top of ours.
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 0, FileOptions.SequentialScan);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }

        var buffer = ArrayPool<byte>.Shared.Rent(ChunkSize);
        try
        {
            using (stream)
            {
                var state = new JsonReaderState(Options);
                var filled = 0;
                var final = false;
                while (true)
                {
                    if (!final)
                    {
                        var read = stream.Read(buffer, filled, buffer.Length - filled);
                        if (read == 0) final = true;
                        filled += read;
                    }

                    var reader = new Utf8JsonReader(buffer.AsSpan(0, filled), final, state);
                    while (reader.Read())
                        if (!visitor.Visit(ref reader)) return true;
                    if (final) return true;

                    state = reader.CurrentState;
                    var consumed = (int)reader.BytesConsumed;
                    var rest = filled - consumed;
                    if (rest == buffer.Length)
                    {
                        // One token larger than the buffer, such as a long string: grow to hold it.
                        var larger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                        buffer.AsSpan(0, rest).CopyTo(larger);
                        ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
                        buffer = larger;
                    }
                    else if (consumed > 0)
                    {
                        buffer.AsSpan(consumed, rest).CopyTo(buffer);
                    }
                    filled = rest;
                }
            }
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { return false; }
        finally
        {
            // Credentials files pass through this buffer: never leave them in the shared pool.
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }
}

/// <summary>
/// Up to three string properties of one object: the root object, or the object under a root property
/// (<c>oauthAccount</c> in <c>.claude.json</c>). Stops once that object ends or every key is found.
/// </summary>
internal struct StringFields : IJsonVisitor
{
    private readonly byte[]? _container;
    private readonly byte[][] _keys;
    private int _pending;
    private bool _containerNext;
    private bool _inside;
    private int _found;

    public string? First;
    public string? Second;
    public string? Third;

    public StringFields(byte[]? container, byte[][] keys)
    {
        _container = container;
        _keys = keys;
        _pending = -1;
    }

    public bool Visit(ref Utf8JsonReader reader)
    {
        var keyDepth = _container is null ? 1 : 2;
        switch (reader.TokenType)
        {
            case JsonTokenType.PropertyName:
                _pending = -1;
                if (_container is not null && reader.CurrentDepth == 1)
                {
                    _containerNext = reader.ValueTextEquals(_container);
                }
                else if (reader.CurrentDepth == keyDepth && (_container is null || _inside))
                {
                    for (var i = 0; i < _keys.Length; i++)
                        if (reader.ValueTextEquals(_keys[i])) { _pending = i; break; }
                }
                return true;
            case JsonTokenType.StartObject:
                if (_containerNext && reader.CurrentDepth == 1) _inside = true;
                _containerNext = false;
                _pending = -1;
                return true;
            case JsonTokenType.EndObject:
                return !(_inside && reader.CurrentDepth == 1);
            case JsonTokenType.String when _pending >= 0:
                var value = reader.GetString();
                if (_pending == 0) First = value; else if (_pending == 1) Second = value; else Third = value;
                _pending = -1;
                return ++_found < _keys.Length;
            default:
                _pending = -1;
                _containerNext = false;
                return true;
        }
    }
}

/// <summary>Whether the root object has an object under the given property (<c>claudeAiOauth</c>).</summary>
internal struct HasObject : IJsonVisitor
{
    private readonly byte[] _name;
    private bool _next;
    public bool Found;

    public HasObject(byte[] name) => _name = name;

    public bool Visit(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.PropertyName)
        {
            _next = reader.CurrentDepth == 1 && reader.ValueTextEquals(_name);
            return true;
        }
        if (_next)
        {
            Found = reader.TokenType == JsonTokenType.StartObject;
            return false;
        }
        return true;
    }
}

/// <summary>
/// The newest entry of Claude Desktop's <c>plan-usage-history.json</c>
/// (<c>{"samples":[{"t":ms,"org":"…","u":{"fh":pct,"sd":pct}}]}</c>) for one organization.
/// </summary>
internal struct NewestSample : IJsonVisitor
{
    private enum Field { None, Samples, T, Org, U, Fh, Sd }

    private readonly byte[]? _org;
    private Field _pending;
    private bool _inSamples;
    private long _t;
    private bool _hasT, _orgMatches, _hasU;
    private int _fh, _sd;

    public long BestT;
    public int BestFh, BestSd;
    public bool Found;

    public NewestSample(byte[]? org) => _org = org;

    public bool Visit(ref Utf8JsonReader reader)
    {
        var depth = reader.CurrentDepth;
        switch (reader.TokenType)
        {
            case JsonTokenType.PropertyName:
                _pending = depth switch
                {
                    1 when reader.ValueTextEquals("samples"u8) => Field.Samples,
                    3 when _inSamples && reader.ValueTextEquals("t"u8) => Field.T,
                    3 when _inSamples && reader.ValueTextEquals("org"u8) => Field.Org,
                    3 when _inSamples && reader.ValueTextEquals("u"u8) => Field.U,
                    4 when _inSamples && reader.ValueTextEquals("fh"u8) => Field.Fh,
                    4 when _inSamples && reader.ValueTextEquals("sd"u8) => Field.Sd,
                    _ => Field.None,
                };
                return true;
            case JsonTokenType.StartArray:
                if (_pending == Field.Samples && depth == 1) _inSamples = true;
                _pending = Field.None;
                return true;
            case JsonTokenType.EndArray:
                return !(_inSamples && depth == 1);
            case JsonTokenType.StartObject:
                if (_inSamples && depth == 2) { _hasT = _hasU = false; _orgMatches = true; _fh = _sd = 0; }
                if (_pending == Field.U && depth == 3) _hasU = true;
                _pending = Field.None;
                return true;
            case JsonTokenType.EndObject:
                if (_inSamples && depth == 2 && _hasT && _hasU && _orgMatches && (!Found || _t > BestT))
                {
                    Found = true;
                    BestT = _t;
                    BestFh = _fh;
                    BestSd = _sd;
                }
                return true;
            case JsonTokenType.Number:
                if (_pending == Field.T)
                {
                    if (reader.TryGetInt64(out var t)) { _t = t; _hasT = true; }
                    else if (reader.TryGetDouble(out var d)) { _t = (long)d; _hasT = true; }
                }
                else if (_pending == Field.Fh) _fh = Pct(ref reader);
                else if (_pending == Field.Sd) _sd = Pct(ref reader);
                _pending = Field.None;
                return true;
            case JsonTokenType.String:
                if (_pending == Field.Org && _org is not null) _orgMatches = reader.ValueTextEquals(_org);
                _pending = Field.None;
                return true;
            default:
                _pending = Field.None;
                return true;
        }
    }

    private static int Pct(ref Utf8JsonReader reader) =>
        reader.TryGetDouble(out var v) ? (int)Math.Clamp(Math.Round(v), 0, 100) : 0;
}
