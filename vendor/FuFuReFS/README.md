# FuFuReFS

Create independent, writable copies of files or directory trees. On the same Windows ReFS volume, complete clusters can share storage until either copy is changed. On NTFS, across volumes, or on non-Windows systems, `Auto` copies bytes instead. There are no hard links between regular files in the two trees.

适合需要从一份基线创建多个可写副本的构建工具、测试运行器和本地工作区管理器。它是一个 **.NET 8+** 库，不依赖 Git、外部运行时或第三方 NuGet 包，也不会创建、格式化或挂载卷。

## Use it

From the parent of your application directory, clone the library alongside it:

```sh
git clone https://github.com/iron-water/FuFuReFS.git
dotnet add MyApp/MyApp.csproj reference FuFuReFS/src/FuFuReFS/FuFuReFS.csproj
```

```csharp
using FuFuReFS;

// Pass an existing source directory and a NEW destination, e.g. R:\base R:\job-42.
var volume = ReFS.Probe(args[0]);
Console.WriteLine($"{volume.FileSystem}: block cloning={volume.SupportsBlockCloning}, Dev Drive={volume.IsDevDrive}");

var result = ReFS.CloneDirectory(args[0], args[1]);
Console.WriteLine($"{result.Files} files; {result.ClonedBytes} bytes cloned, {result.CopiedBytes} bytes copied");

// Incrementally refresh an existing copy (skips unchanged files/links, clones modified files, deletes stale entries).
var synced = ReFS.SyncDirectory(args[0], args[1]);
Console.WriteLine($"updated={synced.Files}, unchanged={synced.UnchangedFiles}, deleted={synced.DeletedFiles}");

// Fast parallel tree cleanup (POSIX delete + read-only safe on Windows; never follows symlinks/junctions).
ReFS.DeleteDirectory(args[1]);
```

Use `ReFS.CloneFile(source, destination)` for a single regular file. All operations take an optional `CancellationToken` and report **actual** cloned and copied bytes, not estimated space saved.

| Mode | Behavior |
| --- | --- |
| `Auto` (default) | Clone eligible ranges on the same ReFS volume. Fall back to bytewise copying on unsupported volumes, or when the filesystem reports an unsupported operation or its block-reference limit. Other I/O errors propagate. |
| `RequireBlockClone` | Require a compatible volume pair; do not silently fall back on a failed clone request. An empty file, a sub-cluster file, or an unaligned tail cannot share a full cluster. |
| `PhysicalCopy` | Explicit reads and writes, even on ReFS. Useful when rotating a heavily referenced baseline. |

### Options and performance tuning

- `SmallFileBytes` (default `0`): raise the threshold below which files copy physically instead of issuing a block-clone ioctl. On Windows ReFS with 4 KiB clusters, small-file-heavy trees often run fastest around 16–32 KiB if disk space for tiny files is not tight.
- `MaxParallelism` (default `min(ProcessorCount, 8)`): bounds concurrent workers for one tree. Directory traversal uses parallel directory ownership with adaptive chunk stealing for large flat directories.
- `PreserveTimestamps` (default `true`): preserve source file last-write timestamps (via `FileBasicInfo` on Windows). Set to `false` for ephemeral copies that do not rely on file mtimes to skip per-file timestamp updates.
- `CopyBufferBytes` (default `1 MiB`): upper bound for per-worker pooled physical copy buffers; large physical copies also preallocate space on Windows.
- `ReferenceLimitFallbacks` counts files physically recopied after Windows error 347. A Windows Dev Drive is **not** required for plain ReFS block cloning. `ReFS.Probe` caches immutable volume capabilities keyed by mounted volume GUID and serial number so remounts or reformats are reflected immediately.

## Paths and links

- For `CloneDirectory`, the destination's parent must exist, the destination itself must **not** exist, and directory trees must not overlap. For `SyncDirectory`, an absent destination is created and cloned; an existing destination is mirrored in place without following reparse points. Use real paths for the roots, not symlinks or junction ancestors. For a consistent copy, keep the source stable and the destination exclusively owned while cloning.
- Directory cloning and syncing preserve symbolic links and Windows junctions rather than walking into their targets. Absolute links inside the source tree are mapped to the destination, internal relative links stay relative, and external targets stay external. On Windows, creating symbolic links may require Developer Mode or a privilege; junctions do not.
- For a staged copy, set `Links = new LinkMapping(sourceRoot, eventualDestinationRoot)`. For an already moved tree, `ReFS.RebaseLinksAfterMove(newRoot, previousRoot)` retargets its internal absolute links in parallel without following them. Rebasing is in-place, not a transaction.
- `ReFS.DeleteDirectory(path)` deletes trees bottom-up in parallel (using Windows POSIX delete semantics with `IGNORE_READONLY_ATTRIBUTE` where supported) without following symlinks or junctions.
- A copy is visible while being built. On failure or cancellation, `CloneDirectory` cleans up the output it created; for atomic publication, clone to a new sibling and rename it when done. An abrupt process exit can leave that unpublished output for the caller to reclaim.
- This is not a filesystem snapshot or backup tool. It preserves regular-file data, sparseness, and modification times, and Unix file modes on Unix. It does not replicate ACLs, alternate data streams, hard-link topology, or all directory metadata. Directory symlinks pointing outside the tree still grant access to their external targets.

## Build and verify

```sh
dotnet build FuFuReFS.sln -c Release -warnaserror
dotnet run --project tests/FuFuReFS.Tests --no-build -c Release
dotnet pack src/FuFuReFS --no-build -c Release -o artifacts
```

Portable tests explicitly report skipped hardware checks. On Windows, pass an existing directory on a real ReFS volume to require a native test. Add `--quota` to keep 10,000 tiny clones alive and exercise the reference-limit fallback:

```powershell
dotnet run --project tests/FuFuReFS.Tests -c Release -- --refs R:\ --quota
```

The tests create their own random child directories; they do not provision a disk. Licensed under [MIT](LICENSE).
