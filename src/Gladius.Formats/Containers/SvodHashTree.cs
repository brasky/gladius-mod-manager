using System.Security.Cryptography;

namespace Gladius.Formats.Containers;

/// <summary>
/// Layout of the SVOD hash tree in a GOD package (verified against the installed Gladius package).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Sub-hash block of group g: entry i (20 bytes at i * 20) = SHA-1 of data block i of the group.</item>
/// <item>Master hash block (first block of each Data#### file): entry g = SHA-1 of sub-hash block g;
/// the entry after the last group (at 0xCB * 20) = SHA-1 of the next data file's master block.</item>
/// <item>Header 0x37D (SVOD root hash) = SHA-1 of Data0000's master block.</item>
/// <item>Header 0x32C = SHA-1 of header bytes 0x344 to end of file. The header's RSA signature
/// covers this hash.</item>
/// </list>
/// GMM never rewrites any of these: the official emulator rejects a changed header but doesn't
/// check data blocks, so installed mods leave the tree stale on purpose (see <see cref="GodPackageWriter"/>).
/// </remarks>
public static class SvodHashTree
{
    public const int HashSize = 20;
    public const int HeaderContentHashOffset = 0x32C;
    public const int HeaderHashedStart = 0x344;
    public const int RootHashOffset = 0x37D;
    public const int NextMasterEntry = GodPackage.GroupsPerFile * HashSize;

    public static long MasterOffset => 0;

    public static long SubHashOffset(int group) =>
        GodPackage.BlockSize + group * (GodPackage.BlockSize + (long)GodPackage.DataBlocksPerGroup * GodPackage.BlockSize);

    /// <summary>Data-file index, group and index in group of a logical data block.</summary>
    public static (int File, int Group, int Index) Locate(long logicalBlock)
    {
        long b = logicalBlock % GodPackage.DataBlocksPerFile;
        return ((int)(logicalBlock / GodPackage.DataBlocksPerFile),
                (int)(b / GodPackage.DataBlocksPerGroup),
                (int)(b % GodPackage.DataBlocksPerGroup));
    }

    public static byte[] Sha1(ReadOnlySpan<byte> data) => SHA1.HashData(data);

    /// <summary>Checks the hash tree. Returns a list of problems (empty when consistent).</summary>
    /// <param name="lastDataFile">Fully check data files up to this index; later files only feed the
    /// master-block chain. Writes to file N only change files 0..N, so this keeps re-checks fast.</param>
    public static List<string> Verify(string headerPath, int lastDataFile = int.MaxValue, IProgress<int>? progress = null)
    {
        var problems = new List<string>();
        var header = File.ReadAllBytes(headerPath);
        var files = Directory.GetFiles(headerPath + ".data", "Data????").Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var block = new byte[GodPackage.BlockSize];
        byte[]? nextMasterHash = null;

        for (int fi = files.Length - 1; fi >= 0; fi--)
        {
            using var fs = File.OpenRead(files[fi]);
            var master = new byte[GodPackage.BlockSize];
            fs.ReadExactly(master);
            long groupStride = GodPackage.BlockSize + (long)GodPackage.DataBlocksPerGroup * GodPackage.BlockSize;
            int groups = (int)Math.Min(GodPackage.GroupsPerFile, (fs.Length - GodPackage.BlockSize + groupStride - 1) / groupStride);
            var sub = new byte[GodPackage.BlockSize];
            for (int g = 0; g < (fi <= lastDataFile ? groups : 0); g++)
            {
                fs.Position = SubHashOffset(g);
                fs.ReadExactly(sub);
                if (!master.AsSpan(g * HashSize, HashSize).SequenceEqual(Sha1(sub)))
                    problems.Add($"Data{fi:D4} master entry {g} does not match sub-hash block");
                long dataStart = SubHashOffset(g) + GodPackage.BlockSize;
                int blocks = (int)Math.Min(GodPackage.DataBlocksPerGroup, (fs.Length - dataStart) / GodPackage.BlockSize);
                fs.Position = dataStart;
                for (int i = 0; i < blocks; i++)
                {
                    fs.ReadExactly(block);
                    if (!sub.AsSpan(i * HashSize, HashSize).SequenceEqual(Sha1(block)))
                        problems.Add($"Data{fi:D4} group {g} block {i} hash mismatch");
                }
            }
            if (nextMasterHash != null && !master.AsSpan(NextMasterEntry, HashSize).SequenceEqual(nextMasterHash))
                problems.Add($"Data{fi:D4} master chain entry does not match Data{fi + 1:D4}");
            nextMasterHash = Sha1(master);
            progress?.Report(files.Length - fi);
        }

        if (nextMasterHash != null && !header.AsSpan(RootHashOffset, HashSize).SequenceEqual(nextMasterHash))
            problems.Add("Header root hash does not match Data0000 master block");
        if (!header.AsSpan(HeaderContentHashOffset, HashSize).SequenceEqual(Sha1(header.AsSpan(HeaderHashedStart))))
            problems.Add("Header content hash does not match header");
        return problems;
    }
}
