# Install and uninstall timings

Removing One Square took **4.8 seconds** with Texture Remaster, Fast Cutscenes and
Skip Intro Movie still enabled. The same operation previously took 40.3 seconds.

| Operation | Previous GMM | Updated GMM |
|---|---:|---:|
| Full install of all four mods with an existing clean backup | 50.9 s | 26.0 s |
| Remove One Square | 40.3 s | 4.8 s |
| Add One Square back | — | 4.8 s |
| Repeat the unchanged install | — | 0.6 s |

Single local runs on Windows with 32 logical processors, .NET 10 Debug builds, a disposable
Windows package and a separate profile. Timings include CLI startup and read-back. They
exclude the independent SHA-256 comparisons. First-time backup cost varies by drive.

## Where the time went

One texture needs 506,022 compressed bytes in a 32,768-byte slot. Even a small change
to another mod therefore required rebuilding the archive. The old uninstaller spent
32.4 seconds on compression alone. The new path spent 1.2 seconds rebuilding the archive.

* [Repack](../../src/Gladius.Formats/Bec/BecArchive.cs) processes roughly 64 MiB at a time
  with up to eight workers and writes results in original order. Shared streams get one owner.
* [Reuse](../../src/Gladius.Formats/Bec/BecRepackCache.cs) keeps hashes in the install
  record, about 1.1 MiB for this game. Compressed bytes stay in the installed archive.
  Each candidate must match its source, compression policy, alignment and codec.
  A miss triggers compression. The test reused 13,296 streams.
* [Disc staging](../../src/Gladius.Formats/Containers/XdvdfsRepack.cs) reuses the last
  validated layout. It kept 2.62 GB in place and started staging at the first directory
  that referenced a moving file. The retained bytes stay in the restore plan.

## Verification

The full archive matched the old CLI's SHA-256 with and without One Square. All 20 package
data files matched full staging in both directions. Removing Texture Remaster took 5.9 s.
Restoring the remaining mods to vanilla took 7.6 s and every file matched the backup manifest.

An older install builds its cache on the next repack. Native mods, interrupted writes and
changed package or backup metadata still use the full restore path. See the
[installer](../../src/Gladius.Cli/Install.cs) and [snapshot checks](../../src/Gladius.Build/InstallSnapshot.cs).
