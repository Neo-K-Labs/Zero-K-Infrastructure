#region using

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using MonoTorrent.Common;
using PlasmaDownloader.Packages;
using PlasmaShared;
using ZkData;

#endregion

namespace PlasmaDownloader.Torrents
{
    public class TorrentDownloader
    {
        readonly string incomingFolder;
        readonly string mapFolder;
        PlasmaDownloader plasmaDownloader;
        readonly IContentServiceClient plasmaService = GlobalConst.GetContentService();

        public TorrentDownloader(PlasmaDownloader plasmaDownloader)
        {
            this.plasmaDownloader = plasmaDownloader;
            var writable = this.plasmaDownloader.SpringPaths.WritableDirectory;
            mapFolder = string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ZEROK_DATA_DIR"))
                ? Utils.MakePath(writable, "maps")
                : Utils.MakePath(writable, "cache", "downloaded-maps", "maps");
            Utils.CheckPath(mapFolder);
            Utils.CheckPath(Utils.MakePath(this.plasmaDownloader.SpringPaths.WritableDirectory, "games"));
            incomingFolder = Utils.MakePath(this.plasmaDownloader.SpringPaths.Cache, "Incoming");
            Utils.CheckPath(incomingFolder);

        }

        private static Torrent CreateTorrentFromFile(string path)
        {
            try
            {
                var creator = new TorrentCreator();
                creator.Path = path;
                var ms = new MemoryStream();
                creator.Create(ms);
                ms.Seek(0, SeekOrigin.Begin);
                return Torrent.Load(ms);
            }
            catch (Exception ex)
            {
                Trace.TraceWarning("Error creating torrent from file {0}", path);
                return null;
            }
        }


        public TorrentDownload DownloadTorrent(string name)
        {
            Trace.TraceInformation("starting download {0}", name);
            var down = new TorrentDownload(name);


            Task.Factory.StartNew(() => {
                DownloadFileResponse e;
                try
                {
                    e = plasmaService.Query(new DownloadFileRequest() { InternalName = name });
                } catch (Exception ex) {
                    Trace.TraceError("Error downloading {0}: {1}", down.Name, ex);
                    down.Finish(false);
                    return;
                }

                var tryCDN = WebFileDownload.FastCDNEnabled && e?.resourceType == ResourceType.Map;
                if (e?.torrent == null || (!tryCDN && (e.links == null || e.links.Count == 0)))
                {
                    Trace.TraceWarning("Cannot download {0}, not registered or has no links", down.Name);
                    down.Finish(false);
                    return;
                }

                try
                {
                    var tor = Torrent.Load(e.torrent);
                    down.FileName = tor.Files[0].Path;
                    //down.Length = (int)tor.Size;
                    down.Length = 1;//workaround for progress bars
                    down.TypeOfResource = e.resourceType == ResourceType.Map ? DownloadType.MAP : DownloadType.RAPID;


                    foreach (var dependency in e.dependencies)
                    {
                        var dep = plasmaDownloader.GetResource(DownloadType.NOTKNOWN, dependency);
                        if (dep != null) down.AddNeededDownload(dep);
                    }


                    if (!plasmaDownloader.ForceMapRedownload)
                    {
                        var defPath = GetMapOrGamePath(down.TypeOfResource, down.FileName);

                        if (File.Exists(defPath))
                        {
                            var exTor = CreateTorrentFromFile(defPath);
                            if (exTor != null && exTor.InfoHash.Equals(tor.InfoHash))
                            {
                                down.Finish(true);
                                return; // done
                            }
                        }
                    }

                    var official = e.links?.OrderByDescending(x => x.Contains("zero-k.info")).FirstOrDefault();
                    if (down.IsAborted)
                    {
                        down.Finish(false);
                        return;
                    }

                    var wd = new WebFileDownload(official, GetDestPath(down.TypeOfResource, down.FileName), incomingFolder);
                    if (tryCDN)
                    {
                        // ZkLib keeps official archive filenames and can also have the lowercase mirror filename.
                        var names = (e.links ?? Enumerable.Empty<string>())
                            .Select(link => Uri.TryCreate(link, UriKind.Absolute, out var uri)
                                ? Uri.UnescapeDataString(uri.Segments.Last()) : null)
                            .Concat(new[] { down.FileName, down.FileName.ToLowerInvariant() })
                            .Where(file => string.Equals(Path.GetExtension(file), ".sd7", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(Path.GetExtension(file), ".sdz", StringComparison.OrdinalIgnoreCase))
                            .Distinct(StringComparer.Ordinal);
                        wd.PreferredSources = names.Select(file => WebFileDownload.FastCDNUrl("maps", name, file)).ToArray();
                        wd.ValidatePreferredFile = path => MatchesTorrent(path, tor);
                    }
                    
                    
                    down.AddNeededDownload(wd);
                    down.Finish(true); // mark current torrent dl as complete - will wait for dependency
                    if (down.IsAborted) wd.Abort();
                    wd.Start(); // start dependent download

                }
                catch (Exception ex)
                {
                    Trace.TraceError("downloading torrent failed {0}", ex);
                    down.Finish(false);
                }

            });
            
            
            return down;
        }

        private static bool MatchesTorrent(string path, Torrent torrent)
        {
            using (var file = File.OpenRead(path))
            using (var sha = SHA1.Create())
            {
                if (file.Length != torrent.Size) return false;
                var buffer = new byte[torrent.PieceLength];
                for (var piece = 0; piece < torrent.Pieces.Count; piece++)
                {
                    int size = (int)Math.Min(buffer.Length, file.Length - file.Position);
                    if (!StreamExtension.ReadExactly(file, buffer, 0, size) ||
                        !torrent.Pieces.IsValid(sha.ComputeHash(buffer, 0, size), piece)) return false;
                }
                return file.Position == file.Length;
            }
        }

        public string[] GetFileDependencies(string name)
        {
            DownloadFileResponse e;
            try
            {
                e = plasmaService.Query(new DownloadFileRequest() { InternalName = name });
                return e.dependencies.ToArray();
            } catch (Exception ex) {
                Trace.TraceError("Error fetching information for {0}: {1}", name, ex);
                return null;
            }
        }

        string GetDestPath(DownloadType type, string fileName)
        {
            return Utils.GetAlternativeFileName(GetMapOrGamePath(type, fileName));
        }

        string GetMapOrGamePath(DownloadType type, string fileName)
        {
            return type == DownloadType.MAP
                ? Utils.MakePath(mapFolder, fileName)
                : Utils.MakePath(plasmaDownloader.SpringPaths.WritableDirectory, "games", fileName);
        }
      
    }
}
