#region using

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.AccessControl;
using System.Threading;

#endregion

namespace PlasmaDownloader
{
    public abstract class Download
    {
        readonly object finishLock = new object();
        bool? individualComplete;
        readonly Stopwatch transferTimer = Stopwatch.StartNew();
        double lastSpeedSample;
        long lastSpeedBytes;
        int lastSpeed;
        protected List<Download> neededDownloads = new List<Download>();
        readonly List<Download> parents = new List<Download>();
        public DownloadType TypeOfResource { get; internal set; }
        public DownloadType DownloadType { get; internal set; }
    

        public double ElapsedSeconds => transferTimer.Elapsed.TotalSeconds;
        public virtual long TransferredBytes => (long)(TotalProgress / 100.0 * TotalLength);
        public int AverageSpeed => ElapsedSeconds > 0 ? BytesPerSecond(TransferredBytes / ElapsedSeconds) : 0;
        public int CurrentSpeed
        {
            get
            {
                double elapsed = ElapsedSeconds;
                double interval = elapsed - lastSpeedSample;
                if (interval < 0.25) return lastSpeed;

                long bytes = TransferredBytes;
                lastSpeed = BytesPerSecond((bytes - lastSpeedBytes) / interval);
                lastSpeedSample = elapsed;
                lastSpeedBytes = bytes;
                return lastSpeed;
            }
        }

        private static int BytesPerSecond(double speed) => (int)Math.Max(0, Math.Min(int.MaxValue, speed));

        protected void RestartTransferTimer()
        {
            lastSpeedSample = 0;
            lastSpeedBytes = 0;
            lastSpeed = 0;
            transferTimer.Restart();
        }

        protected void StopTransferTimer() => transferTimer.Stop();


        public virtual double IndividualProgress { get; protected internal set; }

        public bool IsAborted { get; protected set; }


        /// <summary>
        /// True  - download ok, false - download failed, null - still downloading
        /// </summary>
        public bool? IsComplete { get; protected set; }

        public int Length { get; protected internal set; }
        public string Name { get; protected set; }
        /// <summary>
        /// Alternate name/tag for the download
        /// </summary>
        public string Alias { get; set; }

        public virtual IEnumerable<Download> NeededDownloads { get { return neededDownloads; } }

        public int SecondsRemaining
        {
            get
            {
                var totProg = TotalProgress;
                if (totProg <= 0) return -1;
                return (int)(DateTime.Now.Subtract(Started).TotalSeconds/totProg*(100.0 - totProg));
            }
        }

        public DateTime Started { get; protected set; }

        public string TimeRemaining
        {
            get
            {
                var seconds = SecondsRemaining;
                if (seconds > 3600) return "?";
                else return string.Format("{0}:{1:00}", seconds/60, seconds%60);
            }
        }
        public int TotalLength { get { return Length + neededDownloads.Sum(x => x.TotalLength); } }

        public double TotalProgress
        {
            get
            {
                if (Length > 0 && !NeededDownloads.Any(x => x.Length == 0))
                {
                    // lengths are known, calculate exact progress
                    var totalLength = Length;
                    var doneLength = (IndividualProgress/100.0*Length);
                    foreach (var d in NeededDownloads)
                    {
                        doneLength += (d.TotalProgress/100.0*d.TotalLength);
                        totalLength += d.TotalLength;
                    }
                    return (doneLength*100.0/totalLength);
                }
                else
                {
                    // lengths are not known, weight each download as equal
                    var cnt = 1;
                    var total = IndividualProgress;
                    foreach (var d in NeededDownloads)
                    {
                        total += d.TotalProgress;
                        cnt++;
                    }
                    return total/cnt;
                }
            }
        }

        public EventWaitHandle WaitHandle { get; protected set; }

        protected Download()
        {
            WaitHandle = new EventWaitHandle(false, EventResetMode.ManualReset);
            Started = DateTime.Now;
        }

        public virtual void Abort()
        {
            IsAborted = true;
        }

        protected internal void AddNeededDownload(Download down)
        {
					if (down != this)
					{
						down.parents.Add(this);
						neededDownloads.Add(down);
					} else Trace.TraceWarning(string.Format("{0} depends on itself", down.Name));
        }

        protected internal virtual void Finish(bool isComplete)
        {
            lock (finishLock)
            {
                individualComplete = isComplete;
                if (isComplete) IndividualProgress = 100;

                // todo fix threading this can sometimes fail due to threads
                if (!neededDownloads.Any(x => x.IsComplete == null))
                {
                    // no remaining dependencies
                    if (isComplete) IsComplete = !neededDownloads.Any(x => x.IsComplete == false); // set as complete only if all dependencies are ok
                    else IsComplete = false;
                    StopTransferTimer();
                    WaitHandle.Set();
                }

                foreach (var parent in parents)
                {
                    if (parent != null && parent.individualComplete != null)
                    {
                        // propagate completion up to parent
                        parent.Finish(parent.individualComplete.Value);
                    }
                }
            }
        }
    }
}