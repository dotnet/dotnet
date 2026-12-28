# Signed builds

PR builds and the public scheduled builds only do a dry run of signing. Official builds can sign for real, which can take a large part of their time. Check this page against the code if something looks different.

**Not every official build signs** (`eng/pipelines/official.yml`). Those of release branches do by default. On `main`, only the scheduled build on Saturdays does. The other builds there are unsigned, and the one on Sundays runs CodeQL. Whoever starts a build manually can choose. A job that signs has an `Install MicroBuild plugin` step that succeeded.


## How signing works in the VMR

- **Each repo signs at the end of its own build**, in Arcade's `Sign.proj` (`SignToolTask`). Repos that depend on it only start afterwards. So signing on the critical path delays everything behind it, although it mostly waits and needs little CPU.
- **SignTool works in rounds** (`SignFiles` in `src/arcade/src/Microsoft.DotNet.SignTool/src/BatchSignUtil.cs`). A container, such as a package or an installer, can only be signed after its contents. So it's repacked and signed in a later round, and each round waits for its slowest file. A WiX bundle takes two extra rounds, first for its engine and then for the bundle. They run in parallel with the other files.
- **MicroBuild sends the files of a round in batches**, and only a few batches at a time (#12092). So a single large file can keep a round open for a long time, like the source tarball did (#12090).
- **SignTool skips files that are already signed**, but only for the types that it can check (`VerifySignatures.cs`). Each repo has its own run, so a file of any other type is signed again by every repo that ships it.
- **Apple files are zipped and sent one by one** (`ZipMacFiles` in `SignTool.cs`), so even a few of them take long.
- **Some signing happens outside the repo builds.** `eng/sign-source-built-artifacts.proj` signs the source-built artifacts, and `eng/signing-validation.proj` checks the results with SignCheck.

For the background, see `src/arcade/Documentation/Signing.md`.

## What a public build shows

| | Public build (dry run) | Signed build |
|---|---|---|
| Which files are signed, and in which round | Yes | Yes |
| Time to unpack and repack containers | Yes | Yes |
| Waiting for signing and notarization | No | Yes |
| A binlog for each round (`SigningRound<N>.binlog`, next to the repo's other logs) | No | Yes |

The repo's console log, `artifacts/log/Release/<repo>/<repo>.log`, lists the rounds:

```text
DryRun: True
Round 0: Signing 545 files
Round 1: Signing 14 files
```

The repo's `Build.binlog` also has the times and the files of each round:

```text
dotnet run binlog-timeline.cs -- runtime.Build.binlog --min-task 100000 --messages "Round \d+: |Repacking \d+ containers in|^File '"
```

## Where to look for savings

- **Late rounds with only a few files.** Find out which container they wait for. For example, `.deb` packages used to get a round of their own, because the archive inside them was repacked too late (#12099).
- **Files that are signed twice**, by another tool in the same repo (#12091) or by an earlier repo or job (#12121). Compare the files of each round with those that other repos and jobs sign.
- **Files that nobody ships**, for example from a bootstrap build (#11557).
- **The time before the first round**, in which SignTool unpacks and checks all containers.

## Checking a change

1. **Same files:** compare the rounds of a public build with and without the change. Each repo should sign the same number of files, unless the change is meant to alter that.
2. **SignTool's tests on Windows and Linux.** Some only run on one of them, for example those for `.deb` and `.rpm` packages.
3. **Real files:** run a changed check on files from released packages, and also on unsigned and modified ones.
4. **After the merge:** compare SignCheck's report (`signcheck.xml`) from the next signed build with an earlier one, file by file.

## Reading the times of signed builds

- **Compare single rounds, not whole builds.** Signing uses an external service, and its speed varies. If a round with the same files takes longer, your change isn't the reason.
- **Use a noise band from signed builds of the same branch.** [`job-baseline.cs`](../scripts/job-baseline.cs) can do that with `--branch-builds --pipeline dnceng/internal/1330`. It lists signed jobs separately.
- **Don't carry over times from PR builds.** The same step can take much longer in an official build, and not only because of signing. For example, Defender can use far more CPU on those agents, which slows down everything that reads or writes many small files. Measure both.
- **Skipping a repeated signature keeps the first one, including its flaws.** Signing files again had replaced signatures with a wrong timestamp. They only surfaced when SignTool started to skip files that were already signed (#12153).
