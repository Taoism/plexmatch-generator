using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace PlexMatchGenerator;

internal sealed record AudioTags(string Title, string Artist, string Album, string AlbumArtist, string Year, string Track);

internal static class AudioTagReader
{
    public static AudioTags Read(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return Path.GetExtension(path).Equals(".flac", StringComparison.OrdinalIgnoreCase) ? ReadFlac(stream) : ReadMp3(stream);
        }
        catch (IOException) { return new("", "", "", "", "", ""); }
        catch (UnauthorizedAccessException) { return new("", "", "", "", "", ""); }
    }

    private static AudioTags ReadFlac(Stream stream)
    {
        var marker = new byte[4];
        if (stream.Read(marker) != 4 || Encoding.ASCII.GetString(marker) != "fLaC") return new("", "", "", "", "", "");
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var header = new byte[4];
        while (stream.Read(header) == 4)
        {
            var last = (header[0] & 0x80) != 0;
            var type = header[0] & 0x7f;
            var length = (header[1] << 16) | (header[2] << 8) | header[3];
            if (type == 4 && length <= 4 * 1024 * 1024)
            {
                var block = new byte[length];
                if (stream.Read(block) != block.Length) break;
                var span = block.AsSpan();
                if (span.Length < 8) break;
                var vendorLength = BinaryPrimitives.ReadInt32LittleEndian(span);
                var offset = 4 + vendorLength;
                if (vendorLength < 0 || offset + 4 > span.Length) break;
                var count = BinaryPrimitives.ReadInt32LittleEndian(span[offset..]); offset += 4;
                for (var i = 0; i < count && offset + 4 <= span.Length; i++)
                {
                    var size = BinaryPrimitives.ReadInt32LittleEndian(span[offset..]); offset += 4;
                    if (size < 0 || offset + size > span.Length) break;
                    var entry = Encoding.UTF8.GetString(span.Slice(offset, size)); offset += size;
                    var equals = entry.IndexOf('=');
                    if (equals > 0 && !values.ContainsKey(entry[..equals])) values[entry[..equals]] = entry[(equals + 1)..];
                }
                break;
            }
            if (stream.Seek(length, SeekOrigin.Current) < 0) break;
            if (last) break;
        }
        return Create(values);
    }

    private static AudioTags ReadMp3(Stream stream)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Span<byte> header = stackalloc byte[10];
        if (stream.Read(header) == 10 && Encoding.ASCII.GetString(header[..3]) == "ID3")
        {
            var version = header[3];
            var size = ((header[6] & 0x7f) << 21) | ((header[7] & 0x7f) << 14) | ((header[8] & 0x7f) << 7) | (header[9] & 0x7f);
            var end = Math.Min(stream.Length, stream.Position + size);
            while (stream.Position + (version == 2 ? 6 : 10) <= end)
            {
                var frameHeader = new byte[version == 2 ? 6 : 10];
                if (stream.Read(frameHeader) != frameHeader.Length) break;
                var idLength = version == 2 ? 3 : 4;
                var id = Encoding.ASCII.GetString(frameHeader, 0, idLength);
                if (id.All(char.IsWhiteSpace) || id[0] == '\0') break;
                var frameSize = version == 2
                    ? (frameHeader[3] << 16) | (frameHeader[4] << 8) | frameHeader[5]
                    : version == 4
                        ? ((frameHeader[4] & 0x7f) << 21) | ((frameHeader[5] & 0x7f) << 14) | ((frameHeader[6] & 0x7f) << 7) | (frameHeader[7] & 0x7f)
                        : BinaryPrimitives.ReadInt32BigEndian(frameHeader.AsSpan(4, 4));
                if (frameSize <= 0 || frameSize > end - stream.Position) break;
                var data = new byte[frameSize];
                if (stream.Read(data) != data.Length) break;
                var key = id switch { "TIT2" or "TT2" => "TITLE", "TPE1" or "TP1" => "ARTIST", "TALB" or "TAL" => "ALBUM", "TPE2" or "TP2" => "ALBUMARTIST", "TDRC" or "TYER" or "TYE" => "DATE", "TRCK" or "TRK" => "TRACKNUMBER", _ => "" };
                if (key.Length > 0 && data.Length > 1) values[key] = DecodeText(data);
            }
        }
        if (stream.Length >= 128)
        {
            stream.Position = stream.Length - 128;
            var tag = new byte[128];
            if (stream.Read(tag) == 128 && Encoding.ASCII.GetString(tag, 0, 3) == "TAG")
            {
                AddFallback(values, "TITLE", tag, 3, 30); AddFallback(values, "ARTIST", tag, 33, 30); AddFallback(values, "ALBUM", tag, 63, 30); AddFallback(values, "DATE", tag, 93, 4);
            }
        }
        return Create(values);
    }

    private static string DecodeText(byte[] data)
    {
        var encoding = data[0] switch { 0 => Encoding.Latin1, 1 => Encoding.Unicode, 2 => Encoding.BigEndianUnicode, 3 => Encoding.UTF8, _ => Encoding.Latin1 };
        var value = encoding.GetString(data, 1, data.Length - 1).Trim('\0', ' ', '\r', '\n');
        var separator = value.IndexOf('\0');
        return separator >= 0 ? value[..separator].Trim() : value;
    }

    private static void AddFallback(Dictionary<string, string> values, string key, byte[] data, int offset, int count)
    {
        if (!values.ContainsKey(key)) values[key] = Encoding.Latin1.GetString(data, offset, count).Trim('\0', ' ');
    }

    private static AudioTags Create(Dictionary<string, string> values) => new(
        Get(values, "TITLE"), Get(values, "ARTIST"), Get(values, "ALBUM"), Get(values, "ALBUMARTIST"), Get(values, "DATE").Split('-', '/')[0], Get(values, "TRACKNUMBER"));

    private static string Get(Dictionary<string, string> values, string key) => values.TryGetValue(key, out var value) ? value.Trim() : "";
}
