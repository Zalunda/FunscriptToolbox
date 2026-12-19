using FunscriptToolbox.SubtitlesVerbs.Inputs;
using log4net;
using System;
using System.Diagnostics;
using System.Runtime;
using System.Threading;

namespace FunscriptToolbox.SubtitlesVerbs.Infra
{
    /// <summary>
    /// The memory of the application in the background (web UI mode): the audio of the scenes not used for a while released (read again
    /// from its .wav when needed, see PcmAudio.ReleaseIdleSamples), and a full collect when the process grew (see StartBackgroundCollect).
    /// </summary>
    public static class MemoryJanitor
    {
        // (an audio not used for that long: released, read again from its .wav when needed)
        private static readonly TimeSpan rs_idleFor = TimeSpan.FromMinutes(2);

        private static readonly object rs_collectLock = new object();

        // ---- The collect in the background: .NET keeps the memory of the objects it freed (reserved, not given back to the system) and only
        //      collects all of it when the memory of the machine is high (90%, for the whole machine in Docker: ffmpeg or Whisper could then
        //      fail for lack of memory). Measured: 3.18 GB for 1.33 GB of objects; after a full collect, 1.44 GB. ----
        private static readonly ILog rs_log = LogManager.GetLogger(typeof(MemoryJanitor));
        private static readonly TimeSpan rs_checkEvery = TimeSpan.FromSeconds(30);
        // (grown that much since the last full collect: another one; not more often than that: it stops the application ~1-2 s)
        private const long GrowthBeforeCollectMB = 512;
        // (or that much audio released since the last full collect, see ReleaseIdleSamples: given back to the system)
        private const long ReleasedBeforeCollectMB = 100;
        private static long s_releasedAudioMBSinceCollect;
        // (or grown less, but this much for that long: the memory of a server mostly idle given back too; the memory after the collect is
        //  the new base, a collect that frees nothing is not tried again before it grows this much more)
        private const long SlowGrowthBeforeCollectMB = 100;
        private static readonly TimeSpan rs_slowGrowthCollectAfter = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan rs_minTimeBetweenCollects = TimeSpan.FromMinutes(1);
        private static Timer s_timer;
        private static long s_processMBAfterLastCollect;
        private static long s_lastCollectMs = long.MinValue / 2;

        /// <summary>Starts the full collects in the background (see GrowthBeforeCollectMB). Once.</summary>
        public static void StartBackgroundCollect()
        {
            s_processMBAfterLastCollect = GetProcessMB();
            s_lastCollectMs = Environment.TickCount64;
            s_timer ??= new Timer(_ => CollectIfGrown(), null, rs_checkEvery, rs_checkEvery);
        }

        private static void CollectIfGrown()
        {
            try
            {
                // (the audio of the scenes not used for a while: released, read again from its .wav when needed)
                var releasedMB = ToMB(PcmAudio.ReleaseIdleSamples(rs_idleFor));
                Interlocked.Add(ref s_releasedAudioMBSinceCollect, releasedMB);
                if (releasedMB > 0)
                    WriteLine($"Memory: the audio not used for {rs_idleFor.TotalMinutes} min released ({releasedMB} MB).");

                // (released, it's still in the memory of the process until a full collect)
                var processMB = GetProcessMB();
                var grownMB = processMB - Interlocked.Read(ref s_processMBAfterLastCollect);
                var sinceLastCollect = TimeSpan.FromMilliseconds(Environment.TickCount64 - Interlocked.Read(ref s_lastCollectMs));
                string why = null;
                if (grownMB >= GrowthBeforeCollectMB)
                    why = $"+{grownMB} MB since the last one";
                else if (Interlocked.Read(ref s_releasedAudioMBSinceCollect) >= ReleasedBeforeCollectMB)
                    why = $"{Interlocked.Read(ref s_releasedAudioMBSinceCollect)} MB of audio released";
                else if (grownMB >= SlowGrowthBeforeCollectMB && sinceLastCollect >= rs_slowGrowthCollectAfter)
                    why = $"+{grownMB} MB since the last one, {(int)sinceLastCollect.TotalMinutes} min ago";
                if (why == null || sinceLastCollect < rs_minTimeBetweenCollects)
                    return;
                var watch = Stopwatch.StartNew();
                FullCollect();
                var afterMB = GetProcessMB();
                WriteLine($"Memory: full collect in the background ({why}), {processMB} MB => {afterMB} MB ({watch.ElapsedMilliseconds} ms).");
            }
            catch (Exception ex)
            {
                // (never stops the timer: tried again at the next check)
                rs_log.Error("Memory: the full collect in the background failed.", ex);
                Console.WriteLine($"Memory: the full collect in the background failed: {ex.Message}");
            }
        }

        // (in the log, and in the console: the logs of Docker show only the console)
        private static void WriteLine(string message)
        {
            rs_log.Info(message);
            Console.WriteLine(message);
        }

        // (the large objects, ex. the samples of an audio, compacted too; 'Aggressive': the free memory given back to the system)
        private static void FullCollect()
        {
            lock (rs_collectLock)
            {
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                Interlocked.Exchange(ref s_processMBAfterLastCollect, GetProcessMB());
                Interlocked.Exchange(ref s_lastCollectMs, Environment.TickCount64);
                Interlocked.Exchange(ref s_releasedAudioMBSinceCollect, 0);
            }
        }

        /// <summary>The memory of the process now, in MB.</summary>
        private static long GetProcessMB()
        {
            using var process = Process.GetCurrentProcess();
            return ToMB(process.WorkingSet64);
        }

        private static long ToMB(long bytes) => bytes / (1024 * 1024);
    }
}
