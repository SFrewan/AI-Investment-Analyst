using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using AI.Investment.Domain.Exceptions;
using AI.Investment.Domain.ValueObjects;

namespace AI.Investment.Domain.Execution.History;

/// <summary>
/// PAPER-HARDENING-1B: the one canonical binary encoding every @2 digest, chain record and snapshot payload is built from.
/// </summary>
/// <remarks>
/// <para>Every value is self-delimiting and typed, so no two different value sequences encode to the same bytes:</para>
/// <list type="bullet">
/// <item>a one-byte type tag precedes every value;</item>
/// <item>text: u32 big-endian byte length, then UTF-8 (no normalisation, no culture);</item>
/// <item>integers: i64 big-endian (exact);</item>
/// <item>decimals: the invariant string without exponent or trailing zeros, so 100 and 100.0000 are one value;</item>
/// <item>times: UTC, microsecond resolution (the database's), fixed width <c>yyyy-MM-ddTHH:mm:ss.ffffffZ</c>; a local or
/// unspecified time, or one finer than a microsecond, is refused rather than silently converted or truncated;</item>
/// <item>enums: their name (never the number, never culture-dependent);</item>
/// <item>booleans: one byte 0 or 1; absent values: an explicit null tag.</item>
/// </list>
/// <para>
/// No JSON or general-purpose serializer is involved: their output may change between versions. No machine path, process
/// id, wall-clock reading or database metadata ever enters an encoding.
/// </para>
/// </remarks>
public sealed class PaperCanonicalWriter
{
    internal const byte TagText = 0x01;
    internal const byte TagInt = 0x02;
    internal const byte TagDecimal = 0x03;
    internal const byte TagTime = 0x04;
    internal const byte TagBool = 0x05;
    internal const byte TagNull = 0x06;
    internal const byte TagBytes = 0x07;
    internal const byte TagEnum = 0x08;

    private readonly List<byte> _bytes = [];

    public PaperCanonicalWriter Text(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        _bytes.Add(TagText);
        WriteLengthPrefixed(Encoding.UTF8.GetBytes(value));

        return this;
    }

    public PaperCanonicalWriter Whole(long value)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(b, value);
        _bytes.Add(TagInt);
        _bytes.AddRange(b);

        return this;
    }

    public PaperCanonicalWriter Number(decimal value)
    {
        _bytes.Add(TagDecimal);
        WriteLengthPrefixed(Encoding.UTF8.GetBytes(CanonicalDecimal(value)));

        return this;
    }

    public PaperCanonicalWriter Time(DateTime value)
    {
        _bytes.Add(TagTime);
        WriteLengthPrefixed(Encoding.UTF8.GetBytes(CanonicalTime(value)));

        return this;
    }

    public PaperCanonicalWriter Bool(bool value)
    {
        _bytes.Add(TagBool);
        _bytes.Add(value ? (byte)1 : (byte)0);

        return this;
    }

    public PaperCanonicalWriter Bytes(byte[] value)
    {
        ArgumentNullException.ThrowIfNull(value);
        _bytes.Add(TagBytes);
        WriteLengthPrefixed(value);

        return this;
    }

    public PaperCanonicalWriter Enum<TEnum>(TEnum value)
        where TEnum : struct, System.Enum
    {
        var name = System.Enum.GetName(value)
            ?? throw new DomainValidationException(nameof(value), $"{typeof(TEnum).Name} value {value} has no name; an undefined enum value is never encoded.");
        _bytes.Add(TagEnum);
        WriteLengthPrefixed(Encoding.UTF8.GetBytes(name));

        return this;
    }

    public PaperCanonicalWriter Identifier(Guid value) => Text(value.ToString("D", CultureInfo.InvariantCulture));

    public PaperCanonicalWriter Money(Money value)
    {
        ArgumentNullException.ThrowIfNull(value);

        return Text(value.Currency.Code).Number(value.Amount);
    }

    public PaperCanonicalWriter Null()
    {
        _bytes.Add(TagNull);

        return this;
    }

    public PaperCanonicalWriter OptionalText(string? value) => value is null ? Null() : Text(value);

    public PaperCanonicalWriter OptionalWhole(long? value) => value is null ? Null() : Whole(value.Value);

    public PaperCanonicalWriter OptionalNumber(decimal? value) => value is null ? Null() : Number(value.Value);

    public PaperCanonicalWriter OptionalTime(DateTime? value) => value is null ? Null() : Time(value.Value);

    public PaperCanonicalWriter OptionalMoney(Money? value) => value is null ? Null() : Money(value);

    public PaperCanonicalWriter OptionalIdentifier(Guid? value) => value is null ? Null() : Identifier(value.Value);

    public byte[] ToArray() => [.. _bytes];

    /// <summary>The invariant decimal form: no exponent, no trailing zeros, no culture.</summary>
    public static string CanonicalDecimal(decimal value) => value.ToString("0.############################", CultureInfo.InvariantCulture);

    /// <summary>UTC to the microsecond, fixed width. Refuses a non-UTC kind and sub-microsecond ticks: they are not representable.</summary>
    public static string CanonicalTime(DateTime value)
    {
        if (value.Kind != DateTimeKind.Utc)
        {
            throw new DomainValidationException(nameof(value), $"A canonical time must be UTC; {value.Kind} is never converted implicitly.");
        }

        if (value.Ticks % 10 != 0)
        {
            throw new DomainValidationException(nameof(value), "A canonical time has microsecond resolution; a finer time is not representable.");
        }

        return value.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);
    }

    private void WriteLengthPrefixed(byte[] value)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, checked((uint)value.Length));
        _bytes.AddRange(length);
        _bytes.AddRange(value);
    }
}

/// <summary>Reads exactly what <see cref="PaperCanonicalWriter"/> wrote. Any deviation is a malformed payload, never guessed past.</summary>
public sealed class PaperCanonicalReader
{
    private readonly byte[] _bytes;
    private int _at;

    public PaperCanonicalReader(byte[] bytes) => _bytes = bytes ?? throw new ArgumentNullException(nameof(bytes));

    public bool AtEnd => _at == _bytes.Length;

    public string Text() => Encoding.UTF8.GetString(Prefixed(PaperCanonicalWriter.TagText));

    public long Whole()
    {
        Expect(PaperCanonicalWriter.TagInt);
        Need(8);
        var value = BinaryPrimitives.ReadInt64BigEndian(_bytes.AsSpan(_at, 8));
        _at += 8;

        return value;
    }

    public decimal Number()
    {
        var text = Encoding.UTF8.GetString(Prefixed(PaperCanonicalWriter.TagDecimal));

        if (!decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
            || PaperCanonicalWriter.CanonicalDecimal(value) != text)
        {
            throw Malformed("a decimal is not in canonical form");
        }

        return value;
    }

    public DateTime Time()
    {
        var text = Encoding.UTF8.GetString(Prefixed(PaperCanonicalWriter.TagTime));

        if (!DateTime.TryParseExact(text, "yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var value))
        {
            throw Malformed("a time is not in canonical form");
        }

        return DateTime.SpecifyKind(value, DateTimeKind.Utc);
    }

    public bool Bool()
    {
        Expect(PaperCanonicalWriter.TagBool);
        Need(1);
        var value = _bytes[_at++];

        return value switch
        {
            0 => false,
            1 => true,
            _ => throw Malformed("a boolean is neither 0 nor 1"),
        };
    }

    public byte[] Bytes() => Prefixed(PaperCanonicalWriter.TagBytes);

    public TEnum Enum<TEnum>()
        where TEnum : struct, System.Enum
    {
        var name = Encoding.UTF8.GetString(Prefixed(PaperCanonicalWriter.TagEnum));

        return System.Enum.TryParse<TEnum>(name, ignoreCase: false, out var value) && System.Enum.GetName(value) == name
            ? value
            : throw Malformed($"'{name}' is not a {typeof(TEnum).Name}");
    }

    public Guid Identifier() => System.Guid.TryParseExact(Text(), "D", out var value) ? value : throw Malformed("a guid is not in canonical form");

    public Money Money()
    {
        var currency = Text();

        return ValueObjects.Money.Create(Number(), Currency.Create(currency));
    }

    /// <summary>True (and consumed) when the next value is an explicit null.</summary>
    public bool TryNull()
    {
        Need(1);

        if (_bytes[_at] != PaperCanonicalWriter.TagNull)
        {
            return false;
        }

        _at++;

        return true;
    }

    public string? OptionalText() => TryNull() ? null : Text();

    public long? OptionalWhole() => TryNull() ? null : Whole();

    public decimal? OptionalNumber() => TryNull() ? null : Number();

    public DateTime? OptionalTime() => TryNull() ? null : Time();

    public Guid? OptionalIdentifier() => TryNull() ? null : Identifier();

    public void End()
    {
        if (!AtEnd)
        {
            throw Malformed("trailing bytes after the last field");
        }
    }

    private byte[] Prefixed(byte tag)
    {
        Expect(tag);
        Need(4);
        var length = BinaryPrimitives.ReadUInt32BigEndian(_bytes.AsSpan(_at, 4));
        _at += 4;

        if (length > int.MaxValue)
        {
            throw Malformed("a length exceeds the payload");
        }

        Need((int)length);
        var value = _bytes.AsSpan(_at, (int)length).ToArray();
        _at += (int)length;

        return value;
    }

    private void Expect(byte tag)
    {
        Need(1);

        if (_bytes[_at] != tag)
        {
            throw Malformed($"expected tag 0x{tag:x2}, found 0x{_bytes[_at]:x2} at byte {_at}");
        }

        _at++;
    }

    private void Need(int count)
    {
        if (count < 0 || _at + count > _bytes.Length)
        {
            throw Malformed("the payload ends early");
        }
    }

    private static DomainRuleViolationException Malformed(string detail) =>
        new("PaperCanonical.Malformed", "The canonical payload is malformed: " + detail + ".");
}
