using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ZkData;

namespace PlasmaDownloader.Packages
{
    // Rapid selects the release and provides its file manifest. ZkLib only
    // supplies a different encoding of those same files.
    internal static class GameMirror
    {
        const string Root = "https://cdn.zklib.nk0.dev/game/";
        const int MaxIndex = 1024 * 1024;
        static readonly HttpClient Client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });

        internal static bool IsGame(string repository, string tag, string version, string hash) =>
            repository == "https://repos.springrts.com/zk" && tag != null && tag.StartsWith("zk:", StringComparison.Ordinal) &&
            Regex.IsMatch(version ?? "", @"\AZero-K v[0-9]+(?:\.[0-9]+)+\z") && Regex.IsMatch(hash, @"\A[0-9a-f]{32}\z");

        internal static bool PreferPool(SdpArchive files, Func<Hash, bool> exists)
        {
            // Avoid a full SDZ when Rapid can reuse a substantial part of the game.
            long threshold = files.Files.Sum(f => (long)f.UncompressedSize) / 4;
            long cached = 0;
            foreach (var file in files.Files)
                if (exists(file.Hash) && (cached += file.UncompressedSize) >= threshold) return true;
            return false;
        }

        static JObject Select(byte[] index, string version, string hash, string url)
        {
            using (var reader = new JsonTextReader(new StringReader(new UTF8Encoding(false, true).GetString(index))))
            {
                reader.MaxDepth = 8;
                reader.DateParseHandling = DateParseHandling.None;
                var entries = JArray.Load(reader);
                if (reader.Read()) throw new InvalidDataException("Trailing catalog content");
                var item = entries.Cast<JObject>().SingleOrDefault(row =>
                    (string)row["version"] == version && (string)row["packageHash"] == hash);
                // Older indexes still advertise the original host. Fetch only from Root.
                if (item == null) return null;
                var listed = (string)item["url"];
                if (listed != url && listed != "https://cdn.zk.smkt.ca/game/" + hash + ".sdz") return null;
                if (item["size"]?.Type != JTokenType.Integer ||
                    (long)item["size"] <= 0 || (long)item["size"] > int.MaxValue ||
                    item["sha256"]?.Type != JTokenType.String || !Regex.IsMatch((string)item["sha256"], @"\A[0-9a-f]{64}\z")) return null;
                return item;
            }
        }

        static async Task Fetch(HttpClient client, string url, Stream output, int limit, string digest,
                                Action<int, int> progress, CancellationToken token)
        {
            using (var idle = CancellationTokenSource.CreateLinkedTokenSource(token))
            using (var sha = SHA256.Create())
            {
                idle.CancelAfter(TimeSpan.FromSeconds(12));
                using (var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, idle.Token).ConfigureAwait(false))
                {
                    long? length = response.Content.Headers.ContentLength;
                    if (response.StatusCode != HttpStatusCode.OK || length > limit ||
                        (digest != null && length.HasValue && length != limit))
                        throw new InvalidDataException("Unexpected response status or length");

                    int received = 0;
                    var buffer = new byte[65536];
                    using (var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    {
                        while (true)
                        {
                            idle.CancelAfter(TimeSpan.FromSeconds(25));
                            int n = await input.ReadAsync(buffer, 0, buffer.Length, idle.Token).ConfigureAwait(false);
                            if (n == 0) break;
                            if (n > limit - received) throw new InvalidDataException("Oversized response");
                            output.Write(buffer, 0, n);
                            sha.TransformBlock(buffer, 0, n, null, 0);
                            received += n;
                            progress?.Invoke(received, limit);
                        }
                    }
                    sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    if ((length.HasValue && received != length) || (digest != null && (received != limit ||
                        !string.Equals(BitConverter.ToString(sha.Hash).Replace("-", ""), digest, StringComparison.OrdinalIgnoreCase))))
                        throw new InvalidDataException("Truncated response or SHA-256 mismatch");
                }
            }
        }

        // Never extract archive paths. Require exactly one entry for every
        // Rapid file, with its declared uncompressed length and pool MD5.
        internal static void Verify(Stream stream, SdpArchive files, CancellationToken token)
        {
            var expected = files.Files.ToDictionary(f => f.Name, StringComparer.Ordinal);
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Read, true))
            using (var md5 = MD5.Create())
            {
                if (zip.Entries.Count != expected.Count || !expected.ContainsKey("modinfo.lua"))
                    throw new InvalidDataException("Unexpected game file list");
                var buffer = new byte[65536];
                foreach (var entry in zip.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    if (!expected.TryGetValue(entry.FullName, out var file) || entry.Length != file.UncompressedSize)
                        throw new InvalidDataException("Unexpected game file");
                    expected.Remove(entry.FullName);
                    long remaining = entry.Length;
                    md5.Initialize();
                    using (var input = entry.Open())
                    {
                        int n;
                        while ((n = input.Read(buffer, 0, buffer.Length)) != 0)
                        {
                            token.ThrowIfCancellationRequested();
                            if ((remaining -= n) < 0) throw new InvalidDataException("Oversized game file");
                            md5.TransformBlock(buffer, 0, n, null, 0);
                        }
                    }
                    md5.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    if (remaining != 0 || !md5.Hash.SequenceEqual(file.Hash.data))
                        throw new InvalidDataException("Game file differs from Rapid");
                }
            }
        }

        internal enum Result { Miss, Local, Downloaded }

        internal static async Task<Result> TryInstall(string directory, string version, string hash, SdpArchive files,
            bool enabled, Func<Hash, bool> cached, Action<int, int> progress, CancellationToken cancellation,
            HttpClient client = null)
        {
            if (!Regex.IsMatch(hash, @"\A[0-9a-f]{32}\z")) return Result.Miss;
            string name = hash + ".sdz";
            string target = Path.Combine(directory, name);
            string partial = null;
            try
            {
                cancellation.ThrowIfCancellationRequested();
                if (File.Exists(target))
                {
                    using (var local = File.OpenRead(target)) Verify(local, files, cancellation);
                    return Result.Local;
                }
                if (!enabled || PreferPool(files, cached)) return Result.Miss;

                using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
                using (var index = new MemoryStream())
                {
                    deadline.CancelAfter(TimeSpan.FromMinutes(18));
                    client = client ?? Client;
                    string url = Root + name;
                    using (var catalog = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token))
                    {
                        catalog.CancelAfter(TimeSpan.FromSeconds(25));
                        await Fetch(client, Root + "index.json", index, MaxIndex, null, null, catalog.Token).ConfigureAwait(false);
                    }
                    var selected = Select(index.ToArray(), version, hash, url);
                    if (selected == null) return Result.Miss;

                    Directory.CreateDirectory(directory);
                    string candidate = Path.Combine(directory, "." + Guid.NewGuid().ToString("N") + ".part");
                    using (var output = new FileStream(candidate, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                    {
                        partial = candidate;
                        await Fetch(client, url, output, (int)selected["size"], (string)selected["sha256"],
                                    progress, deadline.Token).ConfigureAwait(false);
                        output.Position = 0;
                        Verify(output, files, deadline.Token);
                    }
                    deadline.Token.ThrowIfCancellationRequested();
                    File.Move(partial, target);
                    partial = null;
                    return Result.Downloaded;
                }
            }
            catch (Exception ex) when (!cancellation.IsCancellationRequested)
            {
                Trace.TraceWarning("ZkLib game unavailable, using Rapid: {0}", ex.Message);
                return Result.Miss;
            }
            finally
            {
                if (partial != null)
                {
                    try { File.Delete(partial); }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        Trace.TraceWarning("Could not remove partial game download: {0}", ex.Message);
                    }
                }
            }
        }
    }
}
