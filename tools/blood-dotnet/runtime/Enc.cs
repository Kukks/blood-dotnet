using System.Text;

namespace Blood.Runtime;

public enum EncCase
{
    Lower,
    Upper,
}

public enum EncBase64
{
    Standard,
    StandardNoPad,
    Url,
    UrlNoPad,
}

public enum EncBase64Mode
{
    Strict,
    Lenient,
}

public enum EncBase32
{
    Standard,
    StandardNoPad,
    Hex,
    HexNoPad,
}

public enum EncPercentSet
{
    Component,
    Path,
    Query,
    Form,
}

public static class Enc
{
    private const string LowerHex = "0123456789abcdef";
    private const string UpperHex = "0123456789ABCDEF";
    private const string StandardAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    private const string UrlAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";

    public static byte hex_digit_lower(ulong value) => (byte)LowerHex[(int)(value & 15)];
    public static byte hex_digit_upper(ulong value) => (byte)UpperHex[(int)(value & 15)];
    public static byte hex_digit_in(ulong value, EncCase letterCase) =>
        letterCase == EncCase.Upper ? hex_digit_upper(value) : hex_digit_lower(value);

    public static Option<byte> hex_nibble(byte value)
    {
        var nibble = value switch
        {
            >= (byte)'0' and <= (byte)'9' => value - (byte)'0',
            >= (byte)'a' and <= (byte)'f' => value - (byte)'a' + 10,
            >= (byte)'A' and <= (byte)'F' => value - (byte)'A' + 10,
            _ => -1,
        };
        return nibble >= 0 ? Option<byte>.Some((byte)nibble) : Option<byte>.None;
    }

    public static string hex_str(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
    public static string hex_32(byte[] bytes) => hex_str(bytes);

    public static ulong hex_decode(string text, byte[] output)
    {
        var bytes = hex_decode_vec(text);
        if (bytes.Count > output.Length)
        {
            throw new FormatException("hex output buffer is too small");
        }

        bytes.CopyTo(output, 0);
        return (ulong)bytes.Count;
    }

    public static List<byte> hex_decode_vec(string text)
    {
        if ((text.Length & 1) != 0)
        {
            throw new FormatException("hex input has an odd number of digits");
        }

        var bytes = Helpers.NewList<byte>(text.Length / 2);
        for (var i = 0; i < text.Length; i += 2)
        {
            var high = HexValue(text[i]);
            var low = HexValue(text[i + 1]);
            if (high < 0 || low < 0)
            {
                throw new FormatException("hex input contains a non-hex digit");
            }

            bytes.Add((byte)((high << 4) | low));
        }

        return bytes;
    }

    public static long PushHexDecoded(List<byte> target, string text, out ulong errorAt)
    {
        if ((text.Length & 1) != 0)
        {
            errorAt = (ulong)text.Length;
            return -1;
        }

        errorAt = 0;
        var bytes = new List<byte>(text.Length / 2);
        for (var i = 0; i < text.Length; i += 2)
        {
            var high = HexValue(text[i]);
            var low = HexValue(text[i + 1]);
            if (high < 0)
            {
                errorAt = (ulong)i;
                return -1;
            }

            if (low < 0)
            {
                errorAt = (ulong)(i + 1);
                return -1;
            }

            bytes.Add((byte)((high << 4) | low));
        }

        Helpers.PushBytes(target, bytes);
        return bytes.Count;
    }

    public static ulong base64_encoded_len(ulong length, EncBase64 alphabet)
    {
        var groups = length / 3;
        var rest = length - groups * 3;
        var tail = rest == 0 ? 0UL : Pads(alphabet) ? 4UL : rest + 1;
        return groups * 4 + tail;
    }

    public static string base64_str(byte[] bytes, EncBase64 alphabet)
    {
        var encoded = Convert.ToBase64String(bytes);
        if (!IsStandard(alphabet))
        {
            encoded = encoded.Replace('+', '-').Replace('/', '_');
        }

        return Pads(alphabet) ? encoded : encoded.TrimEnd('=');
    }

    public static ulong base64_encode_into(byte[] bytes, EncBase64 alphabet, byte[] output)
    {
        var encoded = Encoding.ASCII.GetBytes(base64_str(bytes, alphabet));
        if (encoded.Length > output.Length)
        {
            throw new FormatException("base64 output buffer is too small");
        }

        Array.Copy(encoded, output, encoded.Length);
        return (ulong)encoded.Length;
    }

    public static ulong base64_decode_into(byte[] input, EncBase64 alphabet, byte[] output)
    {
        var bytes = base64_decode_vec(input, alphabet);
        if (bytes.Count > output.Length)
        {
            throw new FormatException("base64 output buffer is too small");
        }

        bytes.CopyTo(output, 0);
        return (ulong)bytes.Count;
    }

    public static ulong base64_decode(byte[] input, EncBase64 alphabet, List<byte> output)
    {
        var bytes = base64_decode_vec(input, alphabet);
        Helpers.PushBytes(output, bytes);
        return (ulong)bytes.Count;
    }

    public static List<byte> base64_decode_vec(byte[] input, EncBase64 alphabet)
    {
        var padded = Pads(alphabet);
        var standard = IsStandard(alphabet);
        var text = Encoding.Latin1.GetString(input);
        if (!padded && text.Contains('=', StringComparison.Ordinal))
        {
            throw new FormatException("base64 padding is not allowed for this alphabet");
        }

        if (padded && text.Length % 4 != 0)
        {
            throw new FormatException("padded base64 length must be a multiple of four");
        }

        var dataLength = text.Length;
        while (dataLength > 0 && text[dataLength - 1] == '=')
        {
            dataLength--;
        }

        var padding = text.Length - dataLength;
        if (padding > 2 || (padded && padding != (4 - dataLength % 4) % 4))
        {
            throw new FormatException("invalid base64 padding");
        }

        if (dataLength % 4 == 1)
        {
            throw new FormatException("invalid base64 length");
        }

        var values = new List<int>(dataLength + 2);
        for (var i = 0; i < dataLength; i++)
        {
            var ch = text[i];
            var value = standard ? StandardAlphabet.IndexOf(ch) : UrlAlphabet.IndexOf(ch);
            if (value < 0)
            {
                throw new FormatException("base64 input contains an invalid character");
            }

            values.Add(value);
        }

        var remainder = values.Count % 4;
        if (remainder == 2 && (values[^1] & 0x0f) != 0)
        {
            throw new FormatException("base64 input has non-zero unused bits");
        }

        if (remainder == 3 && (values[^1] & 0x03) != 0)
        {
            throw new FormatException("base64 input has non-zero unused bits");
        }

        while (values.Count % 4 != 0)
        {
            values.Add(0);
        }

        var output = Helpers.NewList<byte>(values.Count / 4 * 3);
        for (var i = 0; i < values.Count; i += 4)
        {
            var word = (values[i] << 18) | (values[i + 1] << 12) | (values[i + 2] << 6) | values[i + 3];
            output.Add((byte)(word >> 16));
            output.Add((byte)(word >> 8));
            output.Add((byte)word);
        }

        var decodedLength = dataLength * 6 / 8;
        if (output.Count > decodedLength)
        {
            output.RemoveRange(decodedLength, output.Count - decodedLength);
        }

        return output;
    }

    private static bool Pads(EncBase64 alphabet) =>
        alphabet is EncBase64.Standard or EncBase64.Url;

    private static bool IsStandard(EncBase64 alphabet) =>
        alphabet is EncBase64.Standard or EncBase64.StandardNoPad;

    private static int HexValue(char ch) =>
        ch is >= '0' and <= '9' ? ch - '0' :
        ch is >= 'a' and <= 'f' ? ch - 'a' + 10 :
        ch is >= 'A' and <= 'F' ? ch - 'A' + 10 : -1;
}
