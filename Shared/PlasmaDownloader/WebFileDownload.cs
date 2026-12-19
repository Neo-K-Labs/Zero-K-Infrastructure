using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using Newtonsoft.Json.Linq;
using System.Threading;
using System.Threading.Tasks;
using PlasmaShared;
using ZkData;

namespace PlasmaDownloader
{
  public class WebFileDownload: Download
  {
    readonly string targetFilePath;
    readonly string tempFilePath;
    readonly string url;
    WebClient wc;
    static readonly HttpClient cdnClient = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
    { MaxResponseContentBufferSize = 1024 * 1024 };
    readonly CancellationTokenSource cdnCancellation = new CancellationTokenSource();

    internal static bool FastCDNEnabled => Environment.GetEnvironmentVariable("ZEROK_FAST_CDN") == "1";
    internal string ZkLibLookup { get; set; }
    internal Func<string, bool> ValidatePreferredFile { get; set; }
    public bool FromFastCDN { get; private set; }
    private long transferredBytes;
    public override long TransferredBytes => Interlocked.Read(ref transferredBytes);

    private async Task<Uri[]> GetPreferredSources()
    {
      using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cdnCancellation.Token))
      {
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using (var response = await cdnClient.GetAsync("https://api.zklib.nk0.dev/v1/" + ZkLibLookup, timeout.Token).ConfigureAwait(false))
        {
          if (response.StatusCode != HttpStatusCode.OK) return Array.Empty<Uri>();

          var data = JObject.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
          bool replay = ZkLibLookup.StartsWith("replays/", StringComparison.Ordinal);
          var prefix = replay ? "/" + ZkLibLookup + "/" : "/maps/";
          return data.SelectTokens(replay ? "mirrorFile.url" : "maps[*].files[*].zklibUrl")
            .Where(token => token.Type == JTokenType.String)
            .Select(token => Uri.TryCreate((string)token, UriKind.Absolute, out var uri) ? uri : null)
            .Where(uri => uri != null && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
              uri.Host == "cdn.zklib.nk0.dev" && uri.UserInfo.Length == 0 &&
              uri.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal))
            .Distinct().ToArray();
        }
      }
    }

    internal static bool IsReplay(string path)
    {
      using (var file = File.OpenRead(path))
      {
        bool compressed = file.ReadByte() == 0x1f && file.ReadByte() == 0x8b;
        file.Position = 0;
        using (Stream replay = compressed ? (Stream)new GZipStream(file, CompressionMode.Decompress) : file)
        {
          foreach (char c in "spring demofile\0")
            if (replay.ReadByte() != c) return false;
          return true;
        }
      }
    }

    public WebFileDownload(string url, string targetFilePath, string tempFolder, string name = null)
    {
      Name = name ?? url;
      this.url = url;
      this.targetFilePath = targetFilePath;
      if (tempFolder != null) tempFilePath = Utils.MakePath(tempFolder, Path.GetFileName(targetFilePath));
      else tempFilePath = Path.GetTempFileName();
    }

    public void Start()
    {
      if (ZkLibLookup == null) StartOfficial();
      else _ = DownloadPreferredThenOfficial();
    }

    private async Task DownloadPreferredThenOfficial()
    {
      Uri[] sources;
      try
      {
        sources = await GetPreferredSources().ConfigureAwait(false);
      }
      catch (Exception error)
      {
        if (!IsAborted) Trace.TraceWarning("ZkLib lookup for {0} failed: {1}", Name, error.Message);
        StartOfficial();
        return;
      }

      foreach (var source in sources)
      {
        if (IsAborted) break;
        try
        {
          RestartWebTransfer();
          if (await TryDownloadPreferred(source).ConfigureAwait(false) && !IsAborted)
          {
            PublishFile();
            FromFastCDN = true;
            Trace.TraceInformation("{0} downloaded from ZkLib", Name);
            Finish(true);
            return;
          }
        }
        catch (Exception error) when (error is HttpRequestException || error is IOException ||
                                      error is InvalidDataException || error is UnauthorizedAccessException ||
                                      error is OperationCanceledException)
        {
          if (!IsAborted) Trace.TraceWarning("ZkLib download of {0} failed: {1}", Name, error.Message);
        }
        Length = 0;
        IndividualProgress = 0;
        Interlocked.Exchange(ref transferredBytes, 0);
      }

      StartOfficial();
    }

    private async Task<bool> TryDownloadPreferred(Uri source)
    {
      using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cdnCancellation.Token))
      {
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        using (var response = await cdnClient.GetAsync(source, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false))
        {
          if (response.StatusCode != HttpStatusCode.OK) return false;

          long? expected = response.Content.Headers.ContentLength;
          Length = (int)Math.Min(expected ?? 0, int.MaxValue);
          long received = 0;
          using (var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
          using (var output = File.Create(tempFilePath))
          {
            var buffer = new byte[65536];
            while (true)
            {
              timeout.CancelAfter(TimeSpan.FromSeconds(15));
              int count = await input.ReadAsync(buffer, 0, buffer.Length, timeout.Token).ConfigureAwait(false);
              if (count == 0) break;
              await output.WriteAsync(buffer, 0, count, timeout.Token).ConfigureAwait(false);
              received += count;
              Interlocked.Exchange(ref transferredBytes, received);
              if (expected > 0) IndividualProgress = 100.0 * received / expected.Value;
            }
          }

          StopTransferTimer();
          return received > 0 && (!expected.HasValue || received == expected) && ValidatePreferredFile(tempFilePath);
        }
      }
    }

    private void StartOfficial()
    {
      if (IsAborted || url == null)
      {
        Fail();
        return;
      }

      RestartWebTransfer();
      var newWebClient = new WebClient { Proxy = null };
      wc = newWebClient;
      newWebClient.DownloadProgressChanged += wc_ProgressChanged;
      newWebClient.DownloadFileCompleted += wc_DownloadFileCompleted;
      try
      {
        newWebClient.DownloadFileAsync(new Uri(url), tempFilePath, this);
        if (IsAborted) newWebClient.CancelAsync();
      }
      catch (Exception ex)
      {
        newWebClient.Dispose();
        Trace.TraceError("Could not start downloading {0}: {1}", Name, ex);
        Fail();
      }
    }

    public override void Abort()
    {
        IsAborted = true;
        cdnCancellation.Cancel();
        wc?.CancelAsync();
    }

    private void RestartWebTransfer()
    {
      Interlocked.Exchange(ref transferredBytes, 0);
      RestartTransferTimer();
    }

    private void PublishFile()
    {
      if (File.Exists(targetFilePath)) File.Replace(tempFilePath, targetFilePath, null);
      else File.Move(tempFilePath, targetFilePath);
    }

    private void Fail()
    {
      try { File.Delete(tempFilePath); }
      catch (IOException) { }
      catch (UnauthorizedAccessException) { }
      Finish(false);
    }

    void wc_DownloadFileCompleted(object sender, AsyncCompletedEventArgs e)
    {
      StopTransferTimer();
      ((WebClient)sender).Dispose();
      if (e.Error != null || e.Cancelled || IsAborted)
      {
        Trace.TraceError("{0} failed {1}", Name, e.Error);
        Fail();
        return;
      }
      try
      {
        Interlocked.Exchange(ref transferredBytes, new FileInfo(tempFilePath).Length);
        PublishFile();
        Trace.TraceInformation("{0} Completed - {1}", Name, Utils.PrintByteLength(Length));
        Finish(true);
      }
      catch (Exception ex)
      {
        Trace.TraceError("Error moving file from {0} to {1}: {2}", tempFilePath, targetFilePath, ex);
        Fail();
      }
    }

    void wc_ProgressChanged(object sender, DownloadProgressChangedEventArgs e)
    {
      Interlocked.Exchange(ref transferredBytes, e.BytesReceived);
      Length = (int)Math.Max(0, Math.Min(int.MaxValue, e.TotalBytesToReceive));
      IndividualProgress = e.ProgressPercentage;
    }
  }
}