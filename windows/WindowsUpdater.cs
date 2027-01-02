using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

internal sealed class WindowsUpdater
{
    private const string Repository = "ivanlai-2007/dumate-proxy-desktop";
    private const string AssetName = "DuMate-Proxy-Desktop-Windows-x64.zip";
    private const string ExecutableName = "DuMate Proxy.exe";
    private const string ArchiveRoot = "DuMate Proxy/";
    private const long DownloadLimit = 192L * 1024 * 1024;
    private const long ExtractLimit = 384L * 1024 * 1024;
    private readonly string root;
    private static readonly HttpClient GitHub = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
    private static readonly string[] RequiredFiles = {
        ExecutableName, ExecutableName + ".config", "runtime/node.exe",
        "start-proxy.mjs", "app/src/server.mjs", "analytics/requests.mjs", "analytics/dashboard.html"
    };
    private static readonly Regex VersionTag = new Regex(@"^v(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})$");
    private static readonly Regex Digest = new Regex(@"^sha256:[a-f0-9]{64}$", RegexOptions.IgnoreCase);
    private static readonly Regex Device = new Regex(@"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(?:\.|$)", RegexOptions.IgnoreCase);

    internal static Version Current
    {
        get { return typeof(WindowsUpdater).Assembly.GetName().Version; }
    }

    internal WindowsUpdater(string localData)
    {
        if (!String.IsNullOrWhiteSpace(localData) && Path.IsPathRooted(localData) &&
            !localData.StartsWith(@"\\", StringComparison.Ordinal))
            root = Path.Combine(localData, "DuMate Proxy Desktop", "updates");
    }

    internal sealed class Release
    {
        internal Version Version;
        internal Uri Url;
        internal long Size;
        internal string Digest;
    }

    public sealed class ReleaseMetadata
    {
        public string tag_name { get; set; }
        public bool draft { get; set; }
        public bool prerelease { get; set; }
        public AssetMetadata[] assets { get; set; }
    }

    public sealed class AssetMetadata
    {
        public string name { get; set; }
        public string state { get; set; }
        public long size { get; set; }
        public string digest { get; set; }
        public string browser_download_url { get; set; }
    }

    internal static Release ReadRelease(string json, Version installed)
    {
        var metadata = new JavaScriptSerializer().Deserialize<ReleaseMetadata>(json);
        Version available;
        if (metadata == null || metadata.draft || metadata.prerelease ||
            !TryVersion(metadata.tag_name, out available))
            throw new InvalidDataException("Expected a stable release tag.");
        if (available <= installed) return null;

        var matches = (metadata.assets ?? new AssetMetadata[0]).Where(asset =>
            asset != null && asset.name == AssetName && asset.state == "uploaded").ToArray();
        if (matches.Length != 1) throw new InvalidDataException("Expected one Windows asset.");
        var wanted = matches[0];
        string expected = "https://github.com/" + Repository + "/releases/download/" + metadata.tag_name + "/" + AssetName;
        if (wanted.browser_download_url != expected || wanted.size <= 0 || wanted.size > DownloadLimit ||
            wanted.digest == null || !Digest.IsMatch(wanted.digest))
            throw new InvalidDataException("Release asset metadata is incomplete.");

        return new Release {
            Version = available, Url = new Uri(expected), Size = wanted.size,
            Digest = wanted.digest.Substring(7),
        };
    }

    internal static async Task<Release> CheckAsync(Version installed, CancellationToken cancellation)
    {
        var url = new Uri("https://api.github.com/repos/" + Repository + "/releases/latest");
        using (var response = await GetAsync(url, false, cancellation).ConfigureAwait(false))
        using (cancellation.Register(response.Dispose))
        using (var data = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
        using (var text = new MemoryStream())
        {
            await CopyBoundedAsync(data, text, 1024 * 1024, cancellation).ConfigureAwait(false);
            return ReadRelease(Encoding.UTF8.GetString(text.ToArray()), installed);
        }
    }

    internal async Task<string> DownloadAsync(Release release, CancellationToken cancellation)
    {
        if (root == null) throw new IOException("Local update folder is unavailable.");
        Directory.CreateDirectory(root);
        var staging = Path.Combine(root, "download-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            string archive = Path.Combine(staging, "release.zip");
            using (var response = await GetAsync(release.Url, true, cancellation).ConfigureAwait(false))
            using (cancellation.Register(response.Dispose))
            using (var data = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
            using (var file = File.Open(archive, FileMode.CreateNew, FileAccess.Write))
                await CopyBoundedAsync(data, file, release.Size, cancellation).ConfigureAwait(false);

            return StageArchive(staging, archive, release, cancellation);
        }
        finally
        {
            try { Directory.Delete(staging, true); }
            catch (IOException) {}
            catch (UnauthorizedAccessException) {}
        }
    }

    internal string StageArchive(string staging, string archive, Release release, CancellationToken cancellation)
    {
        using (var file = File.OpenRead(archive))
        using (var sha = SHA256.Create())
        {
            if (file.Length != release.Size || !String.Equals(
                BitConverter.ToString(sha.ComputeHash(file)).Replace("-", ""), release.Digest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Download did not match GitHub's digest.");
            file.Position = 0;
            string payload = Path.Combine(staging, "payload");
            Directory.CreateDirectory(payload);
            using (var zip = new ZipArchive(file, ZipArchiveMode.Read, true))
                Extract(zip, payload, cancellation);
            if (!IsPackage(payload, release.Version))
                throw new InvalidDataException("This archive does not contain the expected Windows version.");

            string installed = InstallPath(release.Version);
            // Keep earlier versions and the original portable folder available for recovery.
            cancellation.ThrowIfCancellationRequested();
            if (!Directory.Exists(installed))
                Directory.Move(payload, installed);
            else
                VerifyExistingPayload(payload, installed, sha, cancellation);
            return Path.Combine(installed, ExecutableName);
        }
    }

    private static void VerifyExistingPayload(string payload, string installed, SHA256 sha, CancellationToken cancellation)
    {
        foreach (var path in Directory.EnumerateFiles(payload, "*", SearchOption.AllDirectories))
        {
            cancellation.ThrowIfCancellationRequested();
            var saved = Path.Combine(installed, path.Substring(payload.Length + 1));
            if (!File.Exists(saved)) throw new InvalidDataException("The existing version is incomplete.");
            using (var expected = File.OpenRead(path))
            using (var actual = File.OpenRead(saved))
            {
                if (expected.Length != actual.Length || !sha.ComputeHash(expected).SequenceEqual(sha.ComputeHash(actual)))
                    throw new InvalidDataException("The existing version differs from the verified release.");
            }
        }
    }

    private static void Extract(ZipArchive zip, string target, CancellationToken cancellation)
    {
        long remaining = ExtractLimit;
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (zip.Entries.Count > 1024) throw new InvalidDataException("Too many archive entries.");
        foreach (var entry in zip.Entries)
        {
            cancellation.ThrowIfCancellationRequested();
            string name = entry.FullName.Replace('\\', '/');
            if (!name.StartsWith(ArchiveRoot, StringComparison.Ordinal))
                throw new InvalidDataException("Unexpected archive folder.");
            string relative = name.Substring(ArchiveRoot.Length).TrimEnd('/');
            if (relative.Length == 0)
            {
                if (name == ArchiveRoot) continue;
                throw new InvalidDataException("Unexpected archive entry.");
            }

            string[] parts = relative.Split('/');
            if (parts.Any(part => part.Length == 0 || part.EndsWith(".") || part.EndsWith(" ") ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || Device.IsMatch(part)))
                throw new InvalidDataException("Invalid path in archive.");
            var path = Path.Combine(target, Path.Combine(parts));
            if (name.EndsWith("/", StringComparison.Ordinal)) continue;
            if (!files.Add(relative) || entry.Length > remaining)
                throw new InvalidDataException("Duplicate or oversized archive entry.");
            remaining -= entry.Length;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            // Copy at most the declared length instead of trusting a compressed stream to stop there.
            using (var source = entry.Open())
            using (var output = File.Open(path, FileMode.CreateNew, FileAccess.Write))
            {
                CopyBoundedAsync(source, output, entry.Length, cancellation).GetAwaiter().GetResult();
                if (output.Length != entry.Length) throw new InvalidDataException("Truncated archive entry.");
            }
        }
    }

    private static async Task<HttpResponseMessage> GetAsync(Uri url, bool asset, CancellationToken cancellation)
    {
        for (int redirect = 0; redirect < 5; redirect++)
        {
            if (url.Scheme != "https" || !url.IsDefaultPort || url.UserInfo.Length != 0 ||
                !(asset ? url.Host == "github.com" || url.Host == "release-assets.githubusercontent.com" ||
                    url.Host == "objects.githubusercontent.com" : url.Host == "api.github.com"))
                throw new InvalidDataException("Unexpected GitHub host.");
            using (var request = new HttpRequestMessage(HttpMethod.Get, url))
            {
                request.Headers.UserAgent.ParseAdd("DuMate-Proxy-Desktop/" + Current.ToString(3));
                if (!asset) request.Headers.Accept.ParseAdd("application/vnd.github+json");
                var response = await GitHub.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation)
                    .ConfigureAwait(false);
                if (response.IsSuccessStatusCode) return response;
                using (response)
                {
                    int status = (int)response.StatusCode;
                    if (status < 300 || status > 399 || response.Headers.Location == null)
                        response.EnsureSuccessStatusCode();
                    url = new Uri(url, response.Headers.Location);
                }
            }
        }
        throw new InvalidDataException("Too many GitHub redirects.");
    }

    private static async Task CopyBoundedAsync(Stream source, Stream destination, long maximum, CancellationToken cancellation)
    {
        var buffer = new byte[65536];
        int read;
        while ((read = await source.ReadAsync(buffer, 0, buffer.Length, cancellation).ConfigureAwait(false)) > 0)
        {
            maximum -= read;
            if (maximum < 0) throw new InvalidDataException("GitHub download exceeds its declared size.");
            await destination.WriteAsync(buffer, 0, read, cancellation).ConfigureAwait(false);
        }
    }

    private static bool TryVersion(string tag, out Version version)
    {
        version = null;
        if (String.IsNullOrEmpty(tag) || !VersionTag.IsMatch(tag)) return false;
        return Version.TryParse(tag.Substring(1) + ".0", out version);
    }

    private string InstallPath(Version version)
    {
        return Path.Combine(root, "v" + version.ToString(3));
    }

    private static bool IsPackage(string directory, Version version)
    {
        return RequiredFiles.All(file => File.Exists(Path.Combine(directory, file))) &&
            AssemblyName.GetAssemblyName(Path.Combine(directory, ExecutableName)).Version == version;
    }

    internal string FindInstalledUpdate(Version current)
    {
        if (root == null) return null;
        try
        {
            var marker = Path.Combine(root, "active.txt");
            if (!File.Exists(marker) || new FileInfo(marker).Length > 64) return null;
            Version available;
            if (!TryVersion(File.ReadAllText(marker).Trim(), out available) || available <= current) return null;
            string install = InstallPath(available);
            return IsPackage(install, available) ? Path.Combine(install, ExecutableName) : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (BadImageFormatException) { return null; }
    }

    internal void Activate(string executable, Version version)
    {
        if (root == null) throw new IOException("Local update folder is unavailable.");
        string install = InstallPath(version);
        if (!String.Equals(Path.GetFullPath(executable), Path.Combine(install, ExecutableName), StringComparison.OrdinalIgnoreCase) ||
            !IsPackage(install, version))
            throw new InvalidDataException("Unexpected version activation.");
        string marker = Path.Combine(root, "active.txt");
        string temp = Path.Combine(root, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temp, "v" + version.ToString(3), Encoding.ASCII);
            if (File.Exists(marker)) File.Replace(temp, marker, null);
            else File.Move(temp, marker);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    internal static void Launch(string executable, bool activate)
    {
        using (Process.Start(new ProcessStartInfo(executable, activate ? "--activate-update" : "") {
            WorkingDirectory = Path.GetDirectoryName(executable), UseShellExecute = false
        })) {}
    }
}
