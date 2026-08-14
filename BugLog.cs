using System;
using System.Collections.Generic;
using Sandbox.ModAPI;
using VRage.Game;
using VRage.Game.Components;
using VRage.Utils;

namespace BugColony
{
    /// <summary>
    /// Single logging entry point for the whole mod. Always writes to
    /// SpaceEngineers.log; optionally mirrors to chat so you can watch what is
    /// happening without alt-tabbing to a log file.
    ///
    /// TWO REASONS THIS QUEUES INSTEAD OF CALLING ShowMessage DIRECTLY:
    ///
    /// 1. Thread safety. Not every log site is on the main thread - prefab spawn
    ///    callbacks run on worker threads (visible in the log as "Thread: 10").
    ///    MyLog is safe from anywhere; MyAPIGateway.Utilities.ShowMessage is not.
    ///    Queueing and flushing from an update tick keeps every chat write on the
    ///    main thread.
    ///
    /// 2. Rate limiting. The grid watcher can emit a burst when a whole encounter
    ///    cluster loads at once. Unthrottled that would blow the chat history and
    ///    push away the very line you wanted to read.
    /// </summary>
    public static class BugLog
    {
        private const string Prefix = "[BugColony] ";
        private const string ChatSender = "BugColony";

        /// <summary>Max chat lines per flush. Excess is counted and summarised rather
        /// than dropped silently - a silent drop during diagnosis is worse than noise.</summary>
        private const int MaxChatLinesPerFlush = 6;

        /// <summary>Chat mirroring. The log file always gets everything regardless.</summary>
        public static bool MirrorToChat = true;

        private static readonly object _lock = new object();
        private static readonly Queue<string> _pending = new Queue<string>();
        private static int _suppressed;

        public static void Write(string message)
        {
            if (message == null)
                return;

            // The log always gets it, on whatever thread we are on. This must never
            // be conditional on the chat setting.
            MyLog.Default.WriteLineAndConsole(Prefix + message);

            if (!MirrorToChat)
                return;

            lock (_lock)
            {
                // Bound the queue. If something goes badly wrong and floods, we would
                // rather lose old lines than grow without limit.
                if (_pending.Count >= 200)
                {
                    _suppressed++;
                    return;
                }

                _pending.Enqueue(message);
            }
        }

        /// <summary>Main-thread only. Called from BugLogRelay.</summary>
        public static void Flush()
        {
            string[] batch = null;
            var suppressed = 0;

            lock (_lock)
            {
                if (_pending.Count == 0 && _suppressed == 0)
                    return;

                var take = Math.Min(_pending.Count, MaxChatLinesPerFlush);
                batch = new string[take];

                for (var i = 0; i < take; i++)
                    batch[i] = _pending.Dequeue();

                // Only report suppression once the backlog has drained, otherwise the
                // notice itself competes for the same budget.
                if (_pending.Count == 0)
                {
                    suppressed = _suppressed;
                    _suppressed = 0;
                }
            }

            for (var i = 0; i < batch.Length; i++)
                Show(batch[i]);

            if (suppressed > 0)
                Show("(" + suppressed + " message(s) suppressed - see SpaceEngineers.log)");
        }

        private static void Show(string message)
        {
            try
            {
                // No local player on a dedicated server, so there is nothing to show to.
                if (MyAPIGateway.Utilities == null || MyAPIGateway.Utilities.IsDedicated)
                    return;

                MyAPIGateway.Utilities.ShowMessage(ChatSender, message);
            }
            catch
            {
                // Never let diagnostics break the thing being diagnosed.
            }
        }

        public static void Reset()
        {
            lock (_lock)
            {
                _pending.Clear();
                _suppressed = 0;
            }
        }
    }

    /// <summary>Drives BugLog.Flush on the main thread. Separate tiny component so the
    /// relay keeps working even if HiveManager is disabled or throws.</summary>
    [MySessionComponentDescriptor(MyUpdateOrder.AfterSimulation)]
    public class BugLogRelay : MySessionComponentBase
    {
        public override void UpdateAfterSimulation()
        {
            BugLog.Flush();
        }

        protected override void UnloadData()
        {
            BugLog.Reset();
        }
    }
}
