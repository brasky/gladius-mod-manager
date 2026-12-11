namespace Gladius.Formats.Bec;

/// <summary>Best-effort classification of a BEC payload by its leading bytes, for naming unknown entries.</summary>
public static class PayloadKind
{
    public static string GuessExtension(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 4)
        {
            switch (System.Text.Encoding.ASCII.GetString(data[..4]))
            {
                case "PTTP": return ".ptx";   // texture bundle
                case "VERS": return ".vers";  // generic chunked binary (models, .pan camera tracks, ...)
                case "PAK1": return ".pak";
                case "SGOD": return ".sgod";
                case "PMS2": return ".pms2";
                case "TINT": return ".tint";
            }
        }
        int probe = Math.Min(data.Length, 256);
        int printable = 0;
        foreach (byte b in data[..probe])
            if (b is 9 or 10 or 13 || b is >= 0x20 and < 0x7F) printable++;
        return probe > 0 && printable == probe ? ".txt" : ".bin";
    }
}
