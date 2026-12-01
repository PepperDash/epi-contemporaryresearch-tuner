using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PepperDash.Core;

namespace PepperDash.Essentials.Plugins.ContemporaryResearch.Tuner
{
    /// <summary>
    /// <see cref="IBasicCommunication"/> that answers like a 232-ATSC 4, so the real <see cref="ContemporaryResearchDevice"/>
    /// (and its Mobile Control messengers and bridge joins) can be exercised with no hardware. Registered as a device so
    /// <c>devjson</c> can drive it, e.g. <c>{"deviceKey":"tuner01-comms","methodName":"SetOffline","params":[true]}</c>
    /// or <c>{"deviceKey":"tuner01-comms","methodName":"SimulateLine","params":["&lt;1TM002U0A0002x0"]}</c>.
    /// </summary>
    public class TunerSimulatorComms : Device, IBasicCommunication
    {
        /// <summary>The tuner delays its status responses by about 125 ms; replies are also queued so they never re-enter the caller.</summary>
        private const int ResponseDelayMs = 125;
        private const int RampIntervalMs = 250;

        private readonly TunerSimulator _tuner;
        private readonly object _sync = new object();
        // replies are delivered strictly in the order they were produced, by a single drain task
        private readonly Queue<KeyValuePair<DateTime, string>> _pending = new Queue<KeyValuePair<DateTime, string>>();
        private bool _draining;
        private Timer _rampTimer;
        private bool _offline;
        private bool _connected;

        public event EventHandler<GenericCommMethodReceiveBytesArgs> BytesReceived;
        public event EventHandler<GenericCommMethodReceiveTextArgs> TextReceived;

        public TunerSimulatorComms(string key, TunerSimulator tuner, bool offline = false)
            : base(key)
        {
            _tuner = tuner;
            _offline = offline;
        }

        public bool IsConnected
        {
            get { return _connected && !_offline; }
        }

        public void Connect()
        {
            _connected = true;
            _rampTimer = new Timer(OnRampTick, null, RampIntervalMs, RampIntervalMs);
        }

        public void Disconnect()
        {
            _connected = false;
            if (_rampTimer != null) _rampTimer.Dispose();
            _rampTimer = null;
        }

        public void SendText(string text)
        {
            if (_offline || string.IsNullOrEmpty(text)) return;

            lock (_sync)
            {
                // a command string may carry several commands, each ending in CR; replies are enqueued in the same
                // critical section that processes them so their order always matches the order of the commands
                foreach (var command in text.Split(new[] { '\r' }, StringSplitOptions.RemoveEmptyEntries))
                    foreach (var response in _tuner.Process(command))
                        EnqueueLocked(response);
            }
        }

        public void SendBytes(byte[] bytes)
        {
            SendText(Encoding.ASCII.GetString(bytes));
        }

        /// <summary>Console: drop all commands and stop replying (or resume), as if the unit were unreachable</summary>
        public void SetOffline(bool offline)
        {
            _offline = offline;
        }

        /// <summary>Console: deliver a raw line to the plugin, e.g. to mimic a front panel change</summary>
        public void SimulateLine(string line)
        {
            lock (_sync) EnqueueLocked(line);
        }

        private void OnRampTick(object state)
        {
            lock (_sync)
            {
                var audio = _tuner.Tick();
                if (audio != null && !_offline) EnqueueLocked(audio);
            }
        }

        /// <summary>Queue a reply for delivery after the response delay. Caller must hold <see cref="_sync"/>.</summary>
        private void EnqueueLocked(string line)
        {
            _pending.Enqueue(new KeyValuePair<DateTime, string>(DateTime.UtcNow.AddMilliseconds(ResponseDelayMs), line));
            if (_draining) return;
            _draining = true;
            Task.Run(Drain);
        }

        /// <summary>Single FIFO dispatcher: delivers queued replies one at a time, so they are never reordered or concurrent</summary>
        private void Drain()
        {
            while (true)
            {
                KeyValuePair<DateTime, string> next;
                lock (_sync)
                {
                    if (_pending.Count == 0)
                    {
                        _draining = false;
                        return;
                    }
                    next = _pending.Peek();
                }

                var wait = next.Key - DateTime.UtcNow;
                if (wait > TimeSpan.Zero) Thread.Sleep(wait);

                lock (_sync) _pending.Dequeue();

                var handler = TextReceived;
                if (handler != null) handler(this, new GenericCommMethodReceiveTextArgs(next.Value + "\r\n"));
            }
        }
    }
}
