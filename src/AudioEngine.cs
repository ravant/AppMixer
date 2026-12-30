// Watches every playback device for app audio sessions and applies volume, mute and pan.
// All COM work happens on one background thread; the UI reads snapshots and queues commands.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace AppMixer
{
    /// <summary>One mixer channel as the UI sees it. Immutable once published.</summary>
    class ChannelState
    {
        public string Key;
        public string Name;
        public string ExePath;
        public string Device;      // set only when the app plays somewhere other than the default output
        public float Volume;
        public bool Muted;
        public float Pan;          // -1 left .. 1 right
        public bool CanPan;
        public float PeakLeft;
        public float PeakRight;
        public bool Active;        // has a running stream right now
        public bool Quiet;         // not heard recently, so the window hides it
        public bool Listening;     // only captures the output (visualizers, recorders); makes no sound
        public bool Proven;        // has been heard making its own sound
        public long Order;
    }

    class MixerState
    {
        public ChannelState Master; // null when there is no output device
        public List<ChannelState> Channels = new List<ChannelState>();
    }

    class AudioEngine : IDisposable
    {
        const int Render = 0, Multimedia = 1, StateActive = 1, ClsCtxAll = 23;
        const int ScanMs = 700;

        class Device
        {
            public string Id;
            public string Name;
            public IMMDevice Com;
            public IAudioSessionManager2 Manager;
            public IAudioEndpointVolume Volume;
            public IAudioMeterInformation Meter;
            public float PeakLeft, PeakRight;
        }

        class Session
        {
            public string InstanceId;
            public Device Device;
            public object Com;
            public IAudioSessionControl2 Control;
            public ISimpleAudioVolume Volume;
            public IAudioChannelVolume Channels;
            public IAudioMeterInformation Meter;
            public IntPtr Process;
            public bool Active;
            public bool Failed;
            public bool Muted;
            public float Level;
            public float PeakLeft, PeakRight; // before volume and pan
            public Channel Channel;
            public int Score;                 // evidence of listening (+) or making sound (-)
            public bool Listening;
            public bool Proven;
        }

        // What counts as evidence is in Judge. At about 30 samples a second these are 0.5 s and 1.5 s.
        const int ListeningScore = 15, ProvenScore = -45;

        class Channel
        {
            public AppIdentity App;
            public List<Session> Sessions = new List<Session>();
            public long? LastSound;    // clock time in ms; null until first heard
            public bool Listening;
            public bool Proven;
            public long Order;
            // Values chosen in the mixer, so streams the app opens later match its fader.
            public float? WantVolume;
            public bool? WantMute;
            public float Pan;
        }

        readonly Dictionary<string, Device> devices = new Dictionary<string, Device>();
        readonly Dictionary<string, Session> sessions = new Dictionary<string, Session>();
        readonly Dictionary<string, Channel> channels = new Dictionary<string, Channel>();
        readonly Dictionary<string, float> savedPans;
        readonly HashSet<string> knownListeners;
        readonly Queue<Action> commands = new Queue<Action>();
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        readonly Thread thread;
        IMMDeviceEnumerator enumerator;
        string defaultId;
        long nextOrder;
        Guid context = Guid.NewGuid();
        volatile bool stopping;
        volatile MixerState state = new MixerState();

        /// <summary>Set while the window is minimised: polls slowly to stay out of a game's way.</summary>
        public volatile bool Background;

        /// <summary>How long an app can be silent before its channel counts as quiet.</summary>
        public volatile int QuietAfterMs = 30000;

        const float Audible = 0.001f; // -60 dB
        readonly Stopwatch clock = Stopwatch.StartNew();

        public MixerState State { get { return state; } }

        public AudioEngine(IDictionary<string, float> pans, IEnumerable<string> listeners)
        {
            knownListeners = new HashSet<string>(listeners, StringComparer.OrdinalIgnoreCase);
            savedPans = new Dictionary<string, float>(pans, StringComparer.OrdinalIgnoreCase);
            thread = new Thread(Run);
            thread.IsBackground = true;
            thread.Name = "Audio engine";
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
        }

        public void SetVolume(string key, float value)
        {
            value = Clamp(value, 0f, 1f);
            Post(delegate
            {
                if (key == null)
                {
                    Device d = DefaultDevice();
                    if (d != null) d.Volume.SetMasterVolumeLevelScalar(value, ref context);
                    return;
                }
                Channel c;
                if (!channels.TryGetValue(key, out c)) return;
                c.WantVolume = value;
                foreach (Session s in c.Sessions) s.Volume.SetMasterVolume(value, ref context);
            });
        }

        public void SetMute(string key, bool mute)
        {
            Post(delegate
            {
                if (key == null)
                {
                    Device d = DefaultDevice();
                    if (d != null) d.Volume.SetMute(mute, ref context);
                    return;
                }
                Channel c;
                if (!channels.TryGetValue(key, out c)) return;
                c.WantMute = mute;
                foreach (Session s in c.Sessions) s.Volume.SetMute(mute, ref context);
            });
        }

        public void SetPan(string key, float pan)
        {
            pan = Clamp(pan, -1f, 1f);
            Post(delegate
            {
                Channel c;
                if (!channels.TryGetValue(key, out c)) return;
                c.Pan = pan;
                savedPans[key] = pan;
                foreach (Session s in c.Sessions) ApplyPan(s, pan);
            });
        }

        void Post(Action command)
        {
            lock (commands) commands.Enqueue(command);
            wake.Set();
        }

        public void Dispose()
        {
            stopping = true;
            wake.Set();
            thread.Join(2000);
        }

        // ---- engine thread ----

        void Run()
        {
            long nextScan = 0;
            while (!stopping)
            {
                try
                {
                    RunCommands();
                    if (clock.ElapsedMilliseconds >= nextScan)
                    {
                        Scan();
                        nextScan = clock.ElapsedMilliseconds + ScanMs;
                    }
                    Publish();
                }
                catch (Exception ex)
                {
                    // Devices can vanish mid-call. Drop everything and rebuild on the next scan.
                    Trace.WriteLine("Audio engine: " + ex);
                    Reset();
                    nextScan = clock.ElapsedMilliseconds + ScanMs;
                }
                wake.WaitOne(Background ? 300 : 33);
            }
            RunCommands();
            Reset();
        }

        void RunCommands()
        {
            while (true)
            {
                Action command;
                lock (commands)
                {
                    if (commands.Count == 0) return;
                    command = commands.Dequeue();
                }
                try { command(); }
                catch (COMException) { }
                catch (InvalidComObjectException) { }
            }
        }

        void Reset()
        {
            foreach (Session s in new List<Session>(sessions.Values)) Remove(s);
            foreach (Device d in devices.Values) Release(d);
            devices.Clear();
            if (enumerator != null) { Marshal.ReleaseComObject(enumerator); enumerator = null; }
        }

        void Scan()
        {
            if (enumerator == null) enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            ScanDevices();

            foreach (Session s in new List<Session>(sessions.Values))
            {
                int sessionState;
                bool gone = s.Failed || s.Control.GetState(out sessionState) != 0 || sessionState == 2;
                if (!gone && s.Process != IntPtr.Zero) gone = Native.WaitForSingleObject(s.Process, 0) == 0;
                if (gone) Remove(s);
            }

            foreach (Device d in devices.Values) ScanSessions(d);
        }

        void ScanDevices()
        {
            HashSet<string> present = new HashSet<string>();
            IMMDeviceCollection list;
            if (enumerator.EnumAudioEndpoints(Render, StateActive, out list) == 0)
            {
                int count;
                list.GetCount(out count);
                for (int i = 0; i < count; i++)
                {
                    IMMDevice com;
                    if (list.Item(i, out com) != 0) continue;
                    string id;
                    if (com.GetId(out id) != 0) { Marshal.ReleaseComObject(com); continue; }
                    present.Add(id);
                    if (devices.ContainsKey(id)) { Marshal.ReleaseComObject(com); continue; }
                    Device d = OpenDevice(id, com);
                    if (d != null) devices[id] = d;
                }
                Marshal.ReleaseComObject(list);
            }

            foreach (string id in new List<string>(devices.Keys))
            {
                if (present.Contains(id)) continue;
                Device d = devices[id];
                foreach (Session s in new List<Session>(sessions.Values)) if (s.Device == d) Remove(s);
                Release(d);
                devices.Remove(id);
            }

            IMMDevice def;
            defaultId = null;
            if (enumerator.GetDefaultAudioEndpoint(Render, Multimedia, out def) == 0)
            {
                def.GetId(out defaultId);
                Marshal.ReleaseComObject(def);
            }
        }

        static Device OpenDevice(string id, IMMDevice com)
        {
            Device d = new Device();
            d.Id = id;
            d.Com = com;
            d.Manager = Activate(com, typeof(IAudioSessionManager2)) as IAudioSessionManager2;
            d.Volume = Activate(com, typeof(IAudioEndpointVolume)) as IAudioEndpointVolume;
            d.Meter = Activate(com, typeof(IAudioMeterInformation)) as IAudioMeterInformation;
            if (d.Manager == null || d.Volume == null || d.Meter == null) { Release(d); return null; }
            d.Name = ReadDeviceName(com);
            return d;
        }

        static object Activate(IMMDevice device, Type type)
        {
            Guid iid = type.GUID;
            object result;
            return device.Activate(ref iid, ClsCtxAll, IntPtr.Zero, out result) == 0 ? result : null;
        }

        static string ReadDeviceName(IMMDevice device)
        {
            IPropertyStore store;
            if (device.OpenPropertyStore(0, out store) != 0) return "Output";
            PropertyKey key = new PropertyKey();
            key.FormatId = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0");
            key.PropertyId = 14;
            PropVariant value;
            string name = null;
            if (store.GetValue(ref key, out value) == 0)
            {
                if (value.Type == 31) name = Marshal.PtrToStringUni(value.Pointer);
                Native.PropVariantClear(ref value);
            }
            Marshal.ReleaseComObject(store);
            if (string.IsNullOrEmpty(name)) return "Output";
            // "Speakers (Sound Blaster X3)" reads better as "Sound Blaster X3".
            int open = name.IndexOf('(');
            if (open > 0 && name.EndsWith(")")) return name.Substring(open + 1, name.Length - open - 2);
            return name;
        }

        void ScanSessions(Device d)
        {
            IAudioSessionEnumerator list;
            if (d.Manager.GetSessionEnumerator(out list) != 0) return;
            int count;
            list.GetCount(out count);
            for (int i = 0; i < count; i++)
            {
                object com;
                if (list.GetSession(i, out com) != 0 || com == null) continue;
                if (!TryAdd(d, com)) Marshal.ReleaseComObject(com);
            }
            Marshal.ReleaseComObject(list);
        }

        bool TryAdd(Device d, object com)
        {
            IAudioSessionControl2 control = com as IAudioSessionControl2;
            ISimpleAudioVolume volume = com as ISimpleAudioVolume;
            if (control == null || volume == null) return false;

            string id;
            int sessionState;
            if (control.GetSessionInstanceIdentifier(out id) != 0 || sessions.ContainsKey(id)) return false;
            if (control.GetState(out sessionState) != 0 || sessionState == 2) return false;

            int pid;
            control.GetProcessId(out pid);
            bool system = control.IsSystemSoundsSession() == 0;
            IntPtr process = IntPtr.Zero;
            if (!system)
            {
                process = Native.OpenProcess(Native.ProcessQueryLimited | Native.Synchronize, false, pid);
                if (process != IntPtr.Zero && Native.WaitForSingleObject(process, 0) == 0)
                {
                    Native.CloseHandle(process);
                    return false;
                }
            }

            Session s = new Session();
            s.InstanceId = id;
            s.Device = d;
            s.Com = com;
            s.Control = control;
            s.Volume = volume;
            s.Channels = com as IAudioChannelVolume;
            s.Meter = com as IAudioMeterInformation;
            s.Process = process;
            sessions[id] = s;

            string displayName;
            control.GetDisplayName(out displayName);
            AppIdentity app = system ? AppIdentity.SystemSounds : AppIdentity.FromProcess(pid, process, displayName);

            Channel c;
            if (!channels.TryGetValue(app.Key, out c))
            {
                c = new Channel();
                c.App = app;
                c.Order = nextOrder++;
                float saved;
                c.Pan = savedPans.TryGetValue(app.Key, out saved) ? saved : ReadPan(s);
                channels[app.Key] = c;
            }
            c.Sessions.Add(s);
            s.Channel = c;
            if (knownListeners.Contains(app.Key)) { s.Listening = true; s.Score = ListeningScore; }

            if (c.WantVolume.HasValue) s.Volume.SetMasterVolume(c.WantVolume.Value, ref context);
            if (c.WantMute.HasValue) s.Volume.SetMute(c.WantMute.Value, ref context);
            if (savedPans.ContainsKey(app.Key)) ApplyPan(s, c.Pan);
            return true;
        }

        void Remove(Session s)
        {
            sessions.Remove(s.InstanceId);
            foreach (Channel c in new List<Channel>(channels.Values))
            {
                if (!c.Sessions.Remove(s)) continue;
                if (c.Sessions.Count == 0) channels.Remove(c.App.Key);
            }
            if (s.Process != IntPtr.Zero) Native.CloseHandle(s.Process);
            Marshal.ReleaseComObject(s.Com);
        }

        static void Release(Device d)
        {
            if (d.Meter != null) Marshal.ReleaseComObject(d.Meter);
            if (d.Volume != null) Marshal.ReleaseComObject(d.Volume);
            if (d.Manager != null) Marshal.ReleaseComObject(d.Manager);
            Marshal.ReleaseComObject(d.Com);
        }

        Device DefaultDevice()
        {
            Device d;
            return defaultId != null && devices.TryGetValue(defaultId, out d) ? d : null;
        }

        // ---- pan ----

        /// <summary>-1 for a left speaker, 1 for a right one, 0 for centre and subwoofer.</summary>
        static int Side(int index, int count)
        {
            if (count < 2) return 0;
            if (index < 2) return index == 0 ? -1 : 1;
            if (count == 4) return index == 2 ? -1 : 1;
            if (index < 4) return 0;
            return index % 2 == 0 ? -1 : 1;
        }

        void ApplyPan(Session s, float pan)
        {
            int count;
            if (s.Channels == null || s.Channels.GetChannelCount(out count) != 0 || count < 2) return;
            for (int i = 0; i < count; i++)
            {
                int side = Side(i, count);
                // Centre speaker and sub fade with the pan too, so hard left really is only left.
                float gain = side == 0 ? 1f - Math.Abs(pan)
                           : side < 0 ? Math.Min(1f, 1f - pan)
                           : Math.Min(1f, 1f + pan);
                s.Channels.SetChannelVolume(i, gain, ref context);
            }
        }

        static float ReadPan(Session s)
        {
            int count;
            float left, right;
            if (s.Channels == null || s.Channels.GetChannelCount(out count) != 0 || count < 2) return 0f;
            if (s.Channels.GetChannelVolume(0, out left) != 0 || s.Channels.GetChannelVolume(1, out right) != 0) return 0f;
            float max = Math.Max(left, right);
            return max <= 0f ? 0f : (right - left) / max;
        }

        // ---- snapshots ----

        void Publish()
        {
            MixerState next = new MixerState();
            Device def = DefaultDevice();
            foreach (Session s in sessions.Values) ReadSession(s);
            foreach (Device d in devices.Values) ReadMeters(d, d == def);
            if (def != null)
            {
                ChannelState m = new ChannelState();
                m.Name = "Master";
                m.Device = def.Name;
                m.Active = true;
                def.Volume.GetMasterVolumeLevelScalar(out m.Volume);
                def.Volume.GetMute(out m.Muted);
                if (!m.Muted) { m.PeakLeft = def.PeakLeft; m.PeakRight = def.PeakRight; }
                next.Master = m;
            }

            foreach (Channel c in channels.Values)
            {
                ChannelState v = new ChannelState();
                v.Key = c.App.Key;
                v.Name = c.App.Name;
                v.ExePath = c.App.ExePath;
                v.Order = c.Order;
                v.Pan = c.Pan;
                v.Muted = true;
                bool onDefault = false;
                bool anyActive = false;
                bool allListening = true;
                foreach (Session s in c.Sessions)
                {
                    if (s.Failed) continue;
                    c.Proven |= s.Proven;
                    if (!s.Active) continue;
                    anyActive = true;
                    allListening &= s.Listening;
                    // Measured before volume and mute, so an app muted here still counts as playing
                    // and its Mute button stays within reach.
                    if (!s.Listening && Math.Max(s.PeakLeft, s.PeakRight) > Audible) c.LastSound = clock.ElapsedMilliseconds;
                }
                // With nothing running there is nothing to judge, so the last verdict stands.
                if (anyActive) c.Listening = allListening;
                if (c.Proven) { c.Listening = false; knownListeners.Remove(c.App.Key); }
                else if (c.Listening) knownListeners.Add(c.App.Key);

                foreach (Session s in c.Sessions)
                {
                    if (s.Failed) continue;
                    if (s.Device == def) onDefault = true;
                    int count;
                    if (s.Channels != null && s.Channels.GetChannelCount(out count) == 0 && count >= 2) v.CanPan = true;
                    // Show the running stream's level; idle leftovers only count when nothing is running.
                    if (s.Active || !anyActive)
                    {
                        v.Volume = Math.Max(v.Volume, s.Level);
                        v.Muted &= s.Muted;
                    }
                    if (s.Active && !s.Muted && !s.Listening)
                    {
                        // Session meters read the signal before volume and pan, so apply both here.
                        v.PeakLeft = Math.Max(v.PeakLeft, s.PeakLeft * s.Level * LeftGain(c.Pan));
                        v.PeakRight = Math.Max(v.PeakRight, s.PeakRight * s.Level * RightGain(c.Pan));
                    }
                }
                v.Listening = c.Listening;
                v.Proven = c.Proven;
                v.Active = anyActive && !c.Listening;
                v.Quiet = c.Listening || !c.LastSound.HasValue || clock.ElapsedMilliseconds - c.LastSound.Value > QuietAfterMs;
                if (!onDefault && c.Sessions.Count > 0) v.Device = c.Sessions[0].Device.Name;
                next.Channels.Add(v);
            }
            next.Channels.Sort(delegate(ChannelState a, ChannelState b) { return a.Order.CompareTo(b.Order); });
            state = next;
        }

        static void ReadSession(Session s)
        {
            int st;
            if (s.Control.GetState(out st) != 0 || s.Volume.GetMasterVolume(out s.Level) != 0 || s.Volume.GetMute(out s.Muted) != 0)
            {
                s.Failed = true;
                s.Active = false;
                return;
            }
            s.Active = st == 1;
        }

        void ReadMeters(Device d, bool always)
        {
            d.PeakLeft = d.PeakRight = 0f;
            List<Session> active = new List<Session>();
            foreach (Session s in sessions.Values)
            {
                if (s.Device != d) continue;
                s.PeakLeft = s.PeakRight = 0f;
                if (s.Active && s.Meter != null) active.Add(s);
            }
            if (active.Count == 0 && !always) return;

            ReadPeaks(d.Meter, out d.PeakLeft, out d.PeakRight);
            foreach (Session s in active) ReadPeaks(s.Meter, out s.PeakLeft, out s.PeakRight);

            // Only compare readings taken from the same audio block.
            float left, right;
            ReadPeaks(d.Meter, out left, out right);
            if (left == d.PeakLeft && right == d.PeakRight) Judge(d, active);
        }

        /// <summary>
        /// Visualizers and recorders capture the output, and Windows gives them a session that looks just
        /// like a player's. The tell is that their meter repeats the whole mix while other apps make the sound.
        /// </summary>
        static void Judge(Device d, List<Session> active)
        {
            float total = Math.Max(d.PeakLeft, d.PeakRight);
            if (total < 0.003f || total > 0.98f) return; // silence and clipping both look like a match
            float db;
            float gain = d.Volume.GetMasterVolumeLevel(out db) == 0 ? (float)Math.Pow(10, db / 20) : 1f;

            foreach (Session s in active)
            {
                if (s.Proven || s.Muted || s.Level < 0.02f || Math.Max(s.PeakLeft, s.PeakRight) < 0.003f) continue;
                if (!RepeatsOutput(s, d, gain)) { s.Score--; }
                else
                {
                    float others = 0f;
                    bool tie = false;
                    foreach (Session o in active)
                    {
                        if (o == s || o.Muted || o.Listening) continue;
                        float level = Math.Max(o.PeakLeft, o.PeakRight) * o.Level;
                        others += level;
                        tie |= level > 0.003f && RepeatsOutput(o, d, gain);
                    }
                    // Two identical signals: one is copying the other, but this sample can't say which.
                    if (tie) { if (s.Score < 0) s.Score++; }
                    else if (others >= total * 0.5f) s.Score++;
                    else if (others < total * 0.1f) s.Score--; // nobody else could be making this sound
                }

                s.Score = Math.Min(s.Score, ListeningScore);
                if (s.Score == ListeningScore) s.Listening = true;
                // Proof is final, so a real player can't blink in and out of the mixer.
                if (s.Score <= ProvenScore) { s.Proven = true; s.Listening = false; }
            }
        }

        static bool RepeatsOutput(Session s, Device d, float deviceGain)
        {
            // A capture is scaled by its own fader and pan and, on some devices, by the device volume.
            float left = d.PeakLeft * s.Level * LeftGain(s.Channel.Pan);
            float right = d.PeakRight * s.Level * RightGain(s.Channel.Pan);
            return (Near(s.PeakLeft, left) && Near(s.PeakRight, right))
                || (Near(s.PeakLeft, left * deviceGain) && Near(s.PeakRight, right * deviceGain));
        }

        static bool Near(float a, float b) { return Math.Abs(a - b) <= 0.0005f + 0.002f * b; }

        static float LeftGain(float pan) { return Math.Min(1f, 1f - pan); }
        static float RightGain(float pan) { return Math.Min(1f, 1f + pan); }

        static void ReadPeaks(IAudioMeterInformation meter, out float left, out float right)
        {
            left = right = 0f;
            int count;
            if (meter.GetMeteringChannelCount(out count) != 0 || count < 1) return;
            float[] peaks = new float[count];
            if (meter.GetChannelsPeakValues(count, peaks) != 0) return;
            float l = 0f, r = 0f;
            for (int i = 0; i < count; i++)
            {
                int side = Side(i, count);
                if (side <= 0) l = Math.Max(l, peaks[i]);
                if (side >= 0) r = Math.Max(r, peaks[i]);
            }
            left = l;
            right = r;
        }

        static float Clamp(float v, float min, float max) { return v < min ? min : v > max ? max : v; }
    }
}
