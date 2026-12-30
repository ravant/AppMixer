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
        public bool EverActive;    // has had one since the mixer started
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
        }

        class Channel
        {
            public AppIdentity App;
            public List<Session> Sessions = new List<Session>();
            public bool EverActive;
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
        readonly Queue<Action> commands = new Queue<Action>();
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        readonly Thread thread;
        IMMDeviceEnumerator enumerator;
        string defaultId;
        long nextOrder;
        Guid context = Guid.NewGuid();
        volatile bool stopping;
        volatile MixerState state = new MixerState();

        /// <summary>Meters are skipped while the window is minimised, to stay out of a game's way.</summary>
        public volatile bool MetersEnabled = true;

        public MixerState State { get { return state; } }

        public AudioEngine(IDictionary<string, float> pans)
        {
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
            Stopwatch clock = Stopwatch.StartNew();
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
                wake.WaitOne(MetersEnabled ? 33 : 300);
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
            if (def != null)
            {
                ChannelState m = new ChannelState();
                m.Name = "Master";
                m.Device = def.Name;
                m.Active = m.EverActive = true;
                def.Volume.GetMasterVolumeLevelScalar(out m.Volume);
                def.Volume.GetMute(out m.Muted);
                if (MetersEnabled && !m.Muted) ReadPeaks(def.Meter, ref m.PeakLeft, ref m.PeakRight, 1f, 1f);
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
                foreach (Session s in c.Sessions)
                {
                    int st;
                    if (s.Control.GetState(out st) != 0) { s.Failed = true; continue; }
                    s.Active = st == 1;
                    anyActive |= s.Active;
                }
                foreach (Session s in c.Sessions)
                {
                    if (s.Failed) continue;
                    if (s.Device == def) onDefault = true;
                    float volume;
                    bool mute;
                    int count;
                    if (s.Volume.GetMasterVolume(out volume) != 0 || s.Volume.GetMute(out mute) != 0) { s.Failed = true; continue; }
                    if (s.Channels != null && s.Channels.GetChannelCount(out count) == 0 && count >= 2) v.CanPan = true;
                    // Show the running stream's level; idle leftovers only count when nothing is running.
                    if (s.Active || !anyActive)
                    {
                        v.Volume = Math.Max(v.Volume, volume);
                        v.Muted &= mute;
                    }
                    if (s.Active && MetersEnabled && !mute && s.Meter != null)
                    {
                        // Session meters read the signal before volume and pan, so apply both here.
                        float left = volume * Math.Min(1f, 1f - c.Pan);
                        float right = volume * Math.Min(1f, 1f + c.Pan);
                        ReadPeaks(s.Meter, ref v.PeakLeft, ref v.PeakRight, left, right);
                    }
                }
                c.EverActive |= anyActive;
                v.Active = anyActive;
                v.EverActive = c.EverActive;
                if (!onDefault && c.Sessions.Count > 0) v.Device = c.Sessions[0].Device.Name;
                next.Channels.Add(v);
            }
            next.Channels.Sort(delegate(ChannelState a, ChannelState b) { return a.Order.CompareTo(b.Order); });
            state = next;
        }

        static void ReadPeaks(IAudioMeterInformation meter, ref float left, ref float right, float leftGain, float rightGain)
        {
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
            left = Math.Max(left, l * leftGain);
            right = Math.Max(right, r * rightGain);
        }

        static float Clamp(float v, float min, float max) { return v < min ? min : v > max ? max : v; }
    }
}
