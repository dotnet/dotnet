#:property PublishAot=false
// NOT FOR MERGING. Checks the output of a build that used the simulated signing: usage: dotnet run check-simulated-signing.cs -- <report> <directory>...
// Reports files that aren't signed and files that were signed more than once, including the ones in nested archives.
using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

const string Marker = "SIMULATED-SIGNATURE ";
string reportPath = args[0];
string? wix = Environment.GetEnvironmentVariable("WIX_EXE");
var signatures = new Dictionary<string, Dictionary<string, List<string>>>(); // identity -> signature -> locations
var unsigned = new SortedDictionary<string, List<string>>(StringComparer.Ordinal); // file name -> locations
var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
var errors = new List<string>();
var recordLock = new Lock();
var installerLock = new Lock();
var installers = new System.Collections.Concurrent.ConcurrentDictionary<string, string>();

var files = args.Skip(1).SelectMany(directory => Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Select(file => (Root: directory, Path: file)))
    .OrderByDescending(file => new FileInfo(file.Path).Length).ToArray();
Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = 6 }, file =>
{
    using FileStream stream = File.OpenRead(file.Path);
    Visit(Path.GetRelativePath(file.Root, file.Path).Replace('\\', '/'), stream);
});

using (var report = new StreamWriter(reportPath))
{
    foreach (var (kind, count) in counts) report.WriteLine($"COUNT\t{kind}\t{count}");
    foreach (var (name, locations) in unsigned) report.WriteLine($"UNSIGNED\t{name}\t{locations.Count}\t{locations.Min(StringComparer.Ordinal)}");
    foreach (var (identity, bySignature) in signatures.Where(s => s.Value.Count > 1).OrderBy(s => s.Key, StringComparer.Ordinal))
        report.WriteLine($"MULTIPLE\t{identity[..12]}\t{bySignature.Count} signatures\t{string.Join(" <> ", bySignature.Values.Select(l => l.Min(StringComparer.Ordinal)).Order(StringComparer.Ordinal))}");
    foreach (string error in errors) report.WriteLine($"ERROR\t{error}");
}
Console.WriteLine($"files: {counts.Values.Sum()}, unsigned names: {unsigned.Count}, signed more than once: {signatures.Count(s => s.Value.Count > 1)}, errors: {errors.Count}");
foreach (var (kind, count) in counts) Console.WriteLine($"  {kind}: {count}");

void Visit(string location, Stream stream)
{
    string name = location[(location.LastIndexOfAny(['/', '>']) + 1)..];
    string extension = Path.GetExtension(name).ToLowerInvariant();
    try
    {
        if (extension is ".nupkg" or ".zip" or ".vsix" or ".jar")
        {
            using var archive = new ZipArchive(Seekable(stream), ZipArchiveMode.Read);
            string? signature = null;
            foreach (ZipArchiveEntry entry in archive.Entries.Where(e => e.Name.Length > 0))
            {
                if (entry.FullName is ".signature.simulated" or "package/services/digital-signature/simulated" or "META-INF/SIMULATED.SF")
                {
                    using var reader = new StreamReader(entry.Open());
                    signature = Id(reader.ReadToEnd());
                    continue;
                }

                using Stream content = entry.Open();
                Visit($"{location}>{entry.FullName}", content);
            }

            if (extension is ".nupkg" or ".vsix")
            {
                string identity = string.Join("\n", archive.Entries.Where(e => !e.FullName.Contains("simulated")).Select(e => $"{e.FullName} {e.Crc32:x8}").Order(StringComparer.Ordinal));
                Record(extension, name, Hash(Encoding.UTF8.GetBytes(identity)), signature, location);
            }
        }
        else if (name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) || extension == ".tgz")
        {
            using var tar = new TarReader(new GZipStream(stream, CompressionMode.Decompress));
            while (tar.GetNextEntry() is TarEntry entry)
            {
                if (entry.DataStream is Stream content) Visit($"{location}>{entry.Name}", content);
            }
        }
        else if (extension is ".dll" or ".exe" or ".msi" or ".mibc" or ".ps1" or ".psm1" or ".psd1" or ".js")
        {
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            byte[] original = memory.ToArray();
            byte[] bytes = memory.ToArray();
            string? signature = null;
            string identity;
            if (IsPE(bytes, out int directoryEntry))
            {
                int offset = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(directoryEntry));
                int size = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(directoryEntry + 4));
                if (size > 0)
                {
                    signature = Id(Encoding.ASCII.GetString(bytes, offset, Math.Min(size, 400))) ?? "real";
                    bytes.AsSpan(directoryEntry, 8).Clear();
                    bytes = bytes[..offset];
                }
                else if (bytes.AsSpan(Math.Max(0, bytes.Length - 400)).LastIndexOf(Encoding.ASCII.GetBytes(Marker)) is >= 0 and int index)
                {
                    // The simulation appends the signature to files that don't have the extension of a Windows binary.
                    index += Math.Max(0, bytes.Length - 400);
                    signature = Id(Encoding.ASCII.GetString(bytes, index, bytes.Length - index));
                    bytes = bytes[..index];
                }
                identity = Hash(bytes.AsSpan(0, bytes.Length & ~7).ToArray());
            }
            else if (extension is ".exe" or ".dll" or ".mibc")
            {
                return; // not a Windows binary
            }
            else
            {
                string text = Encoding.Latin1.GetString(bytes);
                signature = Id(text) ?? (text.Contains("# SIG # Begin signature block", StringComparison.OrdinalIgnoreCase) || text.Contains("// SIG //") ? "real" : null);
                int index = text.IndexOf(Marker, StringComparison.Ordinal);
                identity = Hash(index < 0 ? bytes : bytes[..index]);
            }
            Record(extension, name, identity, signature, location);

            // Look into installers as well, but only once as that's slow. Bundles contain a section named .wixburn.
            if (extension == ".msi" && !name.StartsWith("dotnet-sdkplaceholder") && installers.TryAdd(Hash(original), name))
            {
                VisitInstaller(location, name, original, (file, target) => Run("msiexec", $"/a \"{file}\" /qn TARGETDIR=\"{target}\""));
            }
            else if (extension == ".exe" && wix is not null && original.AsSpan(0, Math.Min(original.Length, 4096)).IndexOf(".wixburn"u8) >= 0)
            {
                VisitInstaller(location, name, original, (file, target) => Run(wix, $"burn extract \"{file}\" -o \"{target}\""));
            }
        }
    }
    catch (Exception e)
    {
        lock (errors) errors.Add($"{location}: {e.GetType().Name} {e.Message}");
    }
}

void VisitInstaller(string location, string name, byte[] content, Action<string, string> extract)
{
    string directory = Path.Combine(Path.GetTempPath(), "chk", Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(directory);
    try
    {
        string file = Path.Combine(directory, name);
        File.WriteAllBytes(file, content);
        string target = Path.Combine(directory, "x");
        extract(file, target);
        foreach (string nested in Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).Where(f => !(name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) && Path.GetFileName(f) == name)).Order(StringComparer.Ordinal))
        {
            // The payloads of bundles don't have their names.
            using FileStream stream = File.OpenRead(nested);
            byte[] start = new byte[4];
            stream.ReadAtLeast(start, 4, throwOnEndOfStream: false);
            stream.Position = 0;
            string suffix = Path.HasExtension(nested) ? "" : start.AsSpan().SequenceEqual<byte>([0xD0, 0xCF, 0x11, 0xE0]) ? ".msi" : start.AsSpan().StartsWith("MZ"u8) ? ".exe" : "";
            Visit($"{location}>{Path.GetRelativePath(target, nested).Replace('\\', '/')}{suffix}", stream);
        }
    }
    finally
    {
        try { Directory.Delete(directory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

void Run(string fileName, string arguments)
{
    // Windows Installer runs only one installation at a time, and WiX mixes up the files of bundles that it unpacks at the same time.
    using var scope = installerLock.EnterScope();
    using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(fileName, arguments) { UseShellExecute = false, RedirectStandardOutput = true })!;
    process.StandardOutput.ReadToEnd();
    process.WaitForExit();
    if (process.ExitCode != 0) throw new InvalidOperationException($"{fileName} {arguments} failed with {process.ExitCode}");
}

void Record(string kind, string name, string identity, string? signature, string location)
{
    using var scope = recordLock.EnterScope();
    string state = signature is null ? "unsigned" : signature == "real" ? "signed before" : "signed";
    counts[$"{kind} {state}"] = counts.GetValueOrDefault($"{kind} {state}") + 1;
    if (signature is null)
    {
        if (!unsigned.TryGetValue(name, out var locations)) unsigned[name] = locations = [];
        locations.Add(location);
    }
    else if (signature != "real")
    {
        if (!signatures.TryGetValue(identity, out var bySignature)) signatures[identity] = bySignature = [];
        if (!bySignature.TryGetValue(signature, out var locations)) bySignature[signature] = locations = [];
        locations.Add(location);
    }
}

static string? Id(string text) => Regex.Match(text, Marker + "([0-9a-f-]{36})") is { Success: true } match ? match.Groups[1].Value : null;
static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

static Stream Seekable(Stream stream)
{
    if (stream.CanSeek) return stream;
    var memory = new MemoryStream();
    stream.CopyTo(memory);
    memory.Position = 0;
    return memory;
}

static bool IsPE(byte[] bytes, out int directoryEntry)
{
    directoryEntry = 0;
    if (bytes.Length < 512 || bytes[0] != 'M' || bytes[1] != 'Z') return false;
    int header = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(0x3C));
    if (header <= 0 || header + 200 > bytes.Length || bytes[header] != 'P' || bytes[header + 1] != 'E') return false;
    directoryEntry = header + 24 + (BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(header + 24)) == 0x20B ? 112 : 96) + 32;
    return true;
}