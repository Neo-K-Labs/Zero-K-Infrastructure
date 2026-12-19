using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using PlasmaDownloader.Packages;
using ZkData;

class GameMirrorTests : HttpMessageHandler
{
    const string Repo = "https://repos.springrts.com/zk";
    const string Root = "https://cdn.zklib.nk0.dev/game/";
    const string Version = "Zero-K v1.14.12.4";
    const string Package = "bf209d4df106e97376c8fc6d04c90697";
    const string Name = Package + ".sdz";
    static readonly byte[] Contents = Encoding.ASCII.GetBytes("test");
    static readonly string DirectoryPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    static readonly string Target = Path.Combine(DirectoryPath, Name);

    static SdpArchive Manifest()
    {
        var stream = new MemoryStream();
        var writer = new BinaryWriter(stream);
        writer.Write("modinfo.lua"); // one byte length prefix
        writer.Write(Hash.HashBytes(Contents).data);
        writer.Write(0);
        writer.Write(IPAddress.HostToNetworkOrder(Contents.Length));
        stream.Position = 0;
        return new SdpArchive(stream);
    }

    static byte[] Archive(string name = "modinfo.lua", string value = "test")
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
        using (var output = zip.CreateEntry(name).Open())
        {
            var content = Encoding.ASCII.GetBytes(value);
            output.Write(content, 0, content.Length);
        }
        return stream.ToArray();
    }

    public byte[] Body = Archive();
    public string Index;
    public int Requests;
    public HttpStatusCode Status = HttpStatusCode.OK;
    public JObject Entry()
    {
        using (var sha = SHA256.Create())
            return new JObject {
                ["version"] = Version, ["packageHash"] = Package, ["size"] = Body.Length, ["url"] = Root + Name,
                ["sha256"] = BitConverter.ToString(sha.ComputeHash(Body)).Replace("-", "").ToLowerInvariant()
            };
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        bool index = ++Requests == 1;
        Check(request.RequestUri.AbsoluteUri == Root + (index ? "index.json" : Name), "canonical request");
        return Task.FromResult(new HttpResponseMessage(Status) {
            Content = index ? (HttpContent)new StringContent(Index ?? new JArray(Entry()).ToString())
                            : new ByteArrayContent(Body)
        });
    }

    GameMirror.Result Install(bool enabled = true, bool cached = false, CancellationTokenSource cancel = null,
                              Action onProgress = null)
    {
        using (var client = new HttpClient(this, false))
            return GameMirror.TryInstall(DirectoryPath, Version, Package, Manifest(), enabled, h => cached,
                (n, size) => { onProgress?.Invoke(); cancel?.Cancel(); },
                cancel?.Token ?? CancellationToken.None, client).GetAwaiter().GetResult();
    }

    static void Check(bool passed, string label)
    {
        if (!passed) throw new Exception(label);
    }

    void Miss(int requests, bool enabled = true, bool cached = false)
    {
        Check(Install(enabled, cached) == GameMirror.Result.Miss && Requests == requests, "expected Rapid fallback");
        Check(!Directory.EnumerateFiles(DirectoryPath).Any(), "no partial or final file after miss");
    }

    static void Main()
    {
        Directory.CreateDirectory(DirectoryPath);
        try
        {
            Check(GameMirror.IsGame(Repo, "zk:stable", Version, Package), "Rapid game");
            Check(!GameMirror.IsGame(Repo, "zkmenu:stable", Version, Package), "unrelated tag");
            Check(!GameMirror.IsGame(Repo + "e", "zk:stable", Version, Package), "unrelated repository");
            Check(!GameMirror.IsGame(Repo, "zk:stable", Version, "../" + Package), "unsafe hash");
            new GameMirrorTests().Miss(0, enabled: false);
            new GameMirrorTests().Miss(0, cached: true);
            new GameMirrorTests { Status = HttpStatusCode.Redirect }.Miss(1);
            new GameMirrorTests { Status = HttpStatusCode.ServiceUnavailable }.Miss(1);
            new GameMirrorTests { Index = "{" }.Miss(1);
            new GameMirrorTests { Index = new string(' ', 1048577) }.Miss(1);
            var fixture = new GameMirrorTests();
            new GameMirrorTests { Index = new JArray(fixture.Entry(), fixture.Entry()).ToString() }.Miss(1);
            foreach (var change in new[] {
                new JProperty("version", "Zero-K v1.14.12.5"), new JProperty("packageHash", new string('a', 32)),
                new JProperty("url", "https://example.org/game/" + Name), new JProperty("url", Root + "../" + Name),
                new JProperty("size", -1), new JProperty("sha256", Package) })
            {
                var item = fixture.Entry();
                item[change.Name] = change.Value;
                new GameMirrorTests { Index = new JArray(item).ToString() }.Miss(1);
            }
            var truncated = new GameMirrorTests();
            truncated.Index = new JArray(truncated.Entry()).ToString();
            truncated.Body = truncated.Body.Take(10).ToArray();
            truncated.Miss(2);
            var checksum = new GameMirrorTests();
            checksum.Index = new JArray(checksum.Entry()).ToString();
            checksum.Body[0] ^= 1;
            checksum.Miss(2);
            // Correct mirror digest but different upstream contents or path.
            new GameMirrorTests { Body = Archive(value: "evil") }.Miss(2);
            new GameMirrorTests { Body = Archive("../modinfo.lua") }.Miss(2);

            using (var cancel = new CancellationTokenSource())
            {
                try { new GameMirrorTests().Install(cancel: cancel); throw new Exception("cancellation became fallback"); }
                catch (OperationCanceledException) { }
                Check(!Directory.EnumerateFiles(DirectoryPath).Any(), "cancel cleanup");
            }
            var conflict = new GameMirrorTests();
            Check(conflict.Install(onProgress: () => File.WriteAllText(Target, "other")) == GameMirror.Result.Miss,
                  "deployment collision");
            Check(File.ReadAllText(Target) == "other" && Directory.GetFiles(DirectoryPath).Length == 1, "no overwrite");
            File.Delete(Target);
            var other = fixture.Entry();
            other["version"] = "Zero-K v1.14.12.5";
            other["packageHash"] = new string('0', 32);
            var legacy = fixture.Entry();
            legacy["url"] = "https://cdn.zk.smkt.ca/game/" + Name;
            fixture.Index = new JArray(other, legacy).ToString();
            Check(fixture.Install() == GameMirror.Result.Downloaded && fixture.Requests == 2, "exact historical selection");
            Check(File.ReadAllBytes(Target).SequenceEqual(fixture.Body), "game SDZ bytes and name");
            var reuse = new GameMirrorTests();
            Check(reuse.Install(false) == GameMirror.Result.Local && reuse.Requests == 0, "reuse without network");
            Console.WriteLine("Game mirror selection, opt-out, integrity, cancellation, fallback and reuse passed");
        }
        finally { Directory.Delete(DirectoryPath, true); }
    }
}
