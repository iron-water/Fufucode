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
```

Use `ReFS.CloneFile(source, destination)` for a single regular file. Both methods take optional `CloneOptions` and a `CancellationToken`. `CloneReport` counts **actual** cloned and copied bytes, not estimated space saved.

| Mode | Behavior |
| --- | --- |
| `Auto` (default) | Clone eligible ranges on the same ReFS volume. Fall back to bytewise copying on unsupported volumes, or when the filesystem reports an unsupported operation or its block-reference limit. Other I/O errors propagate. |
| `RequireBlockClone` | Require a compatible volume pair; do not silently fall back on a failed clone request. An empty file, a sub-cluster file, or an unaligned tail cannot share a full cluster. |
| `PhysicalCopy` | Explicit reads and writes, even on ReFS. Useful when rotating a heavily referenced baseline. |

`SmallFileBytes` can raise the threshold for physical copies (default `0`); `MaxParallelism` bounds the workers for one tree (default: at most 8). `ReferenceLimitFallbacks` counts files physically recopied after Windows error 347. A Windows Dev Drive is **not** required for plain ReFS block cloning. A probe describes volume capability, not a guarantee for every file; an unknown Dev Drive flag is `null`.

## Paths and links

- The destination's parent must exist. The destination itself must **not** exist, and directory trees must not overlap. Use real paths for the roots, not symlinks or junction ancestors. For a consistent copy, keep the source stable and the destination exclusively owned while cloning.
- Directory cloning preserves symbolic links and Windows junctions rather than walking into their targets. Absolute links inside the source tree are mapped to the destination, internal relative links stay relative, and external targets stay external. On Windows, creating symbolic links may require Developer Mode or a privilege; junctions do not.
- For a staged copy, set `Links = new LinkMapping(sourceRoot, eventualDestinationRoot)`. For an already moved tree, `ReFS.RebaseLinksAfterMove(newRoot, previousRoot)` retargets its internal absolute links without following them. Rebasing is in-place, not a transaction.
- A copy is visible while being built. On failure or cancellation the library cleans up the output it created; for atomic publication, clone to a new sibling and rename it when done. An abrupt process exit can leave that unpublished output for the caller to reclaim.
- This is not a filesystem snapshot or backup tool. It preserves regular-file data and modification times, and Unix file modes on Unix. It does not replicate ACLs, alternate data streams, hard-link topology, or all directory metadata. Directory symlinks pointing outside the tree still grant access to their external targets.

## Build and verify

```sh
dotnet build FuFuReFS.sln -c Release
dotnet run --project tests/FuFuReFS.Tests -c Release
dotnet pack src/FuFuReFS -c Release -o artifacts
```

Portable tests explicitly report skipped hardware checks. On Windows, pass an existing directory on a real ReFS volume to require a native test. Add `--quota` to keep 10,000 tiny clones alive and exercise the reference-limit fallback:

```powershell
dotnet run --project tests/FuFuReFS.Tests -c Release -- --refs R:\ --quota
```

The tests create their own random child directories; they do not provision a disk. Licensed under [MIT](LICENSE).
