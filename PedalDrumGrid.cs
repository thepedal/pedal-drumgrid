using System;
using System.Collections.Generic;
using BuzzGUI.Interfaces;
using Buzz.MachineInterface;

namespace PedalDrumGrid
{
    // ---------------------------------------------------------------------
    // Pedal DrumGrid — multi-out drum-pattern sampler.
    //   * One pattern TRACK per drum lane; the pattern editor IS the trigger
    //     grid (bool Trigger -> ParameterType.Switch -> "1" fires, Core §9).
    //   * Multi-out: out 0 = master sum, outs 1..LANES = routable group
    //     buses; each lane sums into one bus (default i->i+1), several lanes
    //     can share one (Tracker §12). OutputCount has full headroom (§12.2).
    //   * Simultaneous same-step hits recovered via the shape-tolerant
    //     pvalues reader (Core §14/§42, Tracker §16) — load-bearing.
    //   * Swing = per-step trigger delay reusing Chord's ratio math (§3,§11).
    // ---------------------------------------------------------------------
    [MachineDecl(
        Name        = "Pedal DrumGrid",
        ShortName   = "DrumGrid",
        Author      = "thepedal",
        MaxTracks   = PedalDrumGridMachine.LANES,
        OutputCount = PedalDrumGridMachine.LANES + 1)]   // +1 master (§12.2)
    public class PedalDrumGridMachine : IBuzzMachine
    {
        // Single source of truth for the version (AboutWindow §1.3). Bump here.
        internal const string Version = "1.8.2";

        public const int LANES        = 16;
        public const int MUTE_OUTS    = 8;               // Mute Out 1..8 (outs 1..8 only)
        public const int MAX_BLOCK    = 4096;            // generous scratch (§12.5)
        public const float OUT_SCALE  = 32768f;          // float ±1 -> Buzz ±32768 (Core §38)

        readonly IBuzzMachineHost host;
        IBuzz Buzz => host?.Machine?.Graph?.Buzz;

        // ---- right-click menu: About (AboutWindow §1.4) -----------------
        //  ReBuzz finds this by reflection (exact name, public getter). Types
        //  are fully qualified so no new usings can collide with existing names.
        public IEnumerable<IMenuItem> Commands
        {
            get
            {
                yield return new BuzzGUI.Common.MenuItemVM()
                {
                    Text = "About...",
                    Command = new BuzzGUI.Common.SimpleCommand()
                    {
                        CanExecuteDelegate = p => true,
                        ExecuteDelegate    = p => System.Windows.MessageBox.Show(AboutText(), "About Pedal DrumGrid")
                    }
                };
            }
        }

        // Version plus the path and timestamp of the dll actually loaded, so a
        // stale deploy (ReBuzz holding the old file open) is obvious at a glance.
        static string AboutText()
        {
            string where = "";
            try
            {
                string loc = typeof(PedalDrumGridMachine).Assembly.Location;
                if (!string.IsNullOrEmpty(loc))
                    where = "\n\nLoaded from:\n" + loc +
                            "\nBuilt: " + System.IO.File.GetLastWriteTime(loc).ToString("yyyy-MM-dd HH:mm:ss");
            }
            catch { }
            return "Pedal DrumGrid   v" + Version + "\n\n" +
                   "16-lane multi-out drum-pattern sampler for ReBuzz.\n\n" +
                   "github.com/thepedal/pedal-drumgrid" + where;
        }

        // ---- per-lane voices + per-lane stereo scratch -------------------
        readonly Voice[]  _voices  = new Voice[LANES];
        readonly float[][] _trackL = new float[LANES][];
        readonly float[][] _trackR = new float[LANES][];

        // ---- per-lane pending step data (set by setters, consumed in Work)-
        readonly bool[] _hasTrig    = new bool[LANES];
        readonly bool[] _pendTrig   = new bool[LANES];
        readonly int[]  _pendVel    = new int[LANES];
        readonly int[]  _humanizeVel = new int[LANES];  // 0..100 per lane, held; quieter-only velocity jitter
        readonly int[]  _basePitch  = new int[LANES];   // per-lane base tuning (from the kit)
        // Two command/argument slots per lane, captured per row at trigger time.
        readonly int[]  _cmd1 = new int[LANES];
        readonly int[]  _arg1 = new int[LANES];
        readonly int[]  _cmd2 = new int[LANES];
        readonly int[]  _arg2 = new int[LANES];

        // Fixed sub-tick grid for the command columns — independent of the
        // engine's Sub-Tick-Timing setting so Delay/Retrigger/Cut behave the
        // same with it on or off. 12 divides 2/3/4/6 (even and triplet feels).
        const int SUBTICKS_PER_TICK = 12;

        // Command codes (Command 1/2 columns).
        const int CMD_NONE = 0, CMD_DELAY = 1, CMD_RETRIG = 2, CMD_OFFSET = 3,
                  CMD_REVERSE = 4, CMD_PITCH = 5, CMD_CUT = 6;

        // ---- the loaded kit / wavetable bridge ---------------------------
        readonly DrumKit _kit;

        // ---- output routing ----------------------------------------------
        //  Each lane is summed into one group bus (out 1..LANES). Default is the
        //  1:1 mapping lane i -> out i+1; the GUI lets several lanes share a bus
        //  (e.g. four hat lanes -> out 3). Out 0 is always the full master mix,
        //  independent of grouping. Persisted in MachineState v4.
        readonly int[] _laneOut = new int[LANES];

        // ---- globals -----------------------------------------------------
        int  _swing;        // 0..100
        int  _swingUnit;    // 0 = 1/8, 1 = 1/16
        int  _swingPhase;   // 0/1 which step of the pair is delayed
        int  _humanize;     // 0..100, late-only timing jitter on every hit (master)
        int  _masterGain;   // 0..254, 100 = unity (254 = +8.1 dB)

        // ---- output mutes (v1.6.0; v1.6.1 also mutes the lanes in out 0) ----
        //  Outs 1..MUTE_OUTS, index = out number. _busMute is the parameter
        //  state; _busGain is the smoothed 0..1 gain the audio thread ramps
        //  toward it (~5 ms) so a mute never clicks.
        readonly bool[]  _busMute = new bool[MUTE_OUTS + 1];
        readonly float[] _busGain = NewUnityGains();
        readonly bool[]  _muteNow = new bool[MUTE_OUTS + 1];   // per-block snapshot of _busMute
        static float[] NewUnityGains()
        {
            var g = new float[MUTE_OUTS + 1];
            for (int i = 0; i < g.Length; i++) g[i] = 1f;
            return g;
        }
        const float MUTE_RAMP_SEC = 0.005f;

        // ---- transport / row tracking ------------------------------------
        int  _prevSongPos = int.MinValue;
        bool _wasPlaying;
        long _workCalls;
        readonly Random _rng = new Random();

        public PedalDrumGridMachine(IBuzzMachineHost host)
        {
            this.host = host;
            _kit = new DrumKit(() => Buzz);
            for (int t = 0; t < LANES; t++)
            {
                _voices[t]  = new Voice();
                _trackL[t]  = new float[MAX_BLOCK];
                _trackR[t]  = new float[MAX_BLOCK];
                _pendVel[t] = 127;
                _laneOut[t] = t + 1;          // default: lane i -> out i+1
            }
            ScheduleEnsureTracks();   // start with all 16 lanes' tracks (§ below)
        }

        // ---- Initial track count -----------------------------------------
        //  The machine always has 16 lanes, so it should start with 16 pattern
        //  tracks — no manual "add track" needed to expose per-lane Velocity/
        //  Pitch columns. MachineDecl has no MinTracks, so it's set
        //  programmatically. The TrackCount setter modifies machine structure
        //  and must run on the UI thread, never from Work() (Core §21); and
        //  host.Machine is null at construction (Core §16.1). So we queue it on
        //  the dispatcher, idempotently, and only RAISE to 16 once — a user who
        //  later reduces the count isn't fought.
        bool _tracksInit, _tracksScheduled;

        void ScheduleEnsureTracks()
        {
            if (_tracksInit || _tracksScheduled) return;
            _tracksScheduled = true;
            try
            {
                var disp = System.Windows.Application.Current?.Dispatcher;
                if (disp != null) disp.BeginInvoke((Action)EnsureInitialTracks);
                else { _tracksScheduled = false; EnsureInitialTracks(); }
            }
            catch { _tracksScheduled = false; }
        }

        void EnsureInitialTracks()
        {
            _tracksScheduled = false;
            if (_tracksInit) return;
            var m = host?.Machine;
            if (m == null) return;            // not ready yet — a later Work reschedules
            _kit.EnsureWavetableHook();       // v1.8.1: host ready now; hook if the load path couldn't
            try
            {
                if (m.TrackCount < LANES) m.TrackCount = LANES;
                _tracksInit = true;
            }
            catch
            {
                try
                {
                    var p = m.GetType().GetProperty("TrackCount");
                    if (p?.CanWrite == true) { p.SetValue(m, LANES); _tracksInit = true; }
                }
                catch { }
            }
        }

        // ---- DIAGNOSTICS (Core §10 / Tracker §8) -------------------------
        //  Off for release. The guarded calls compile out under `const false`
        //  (dead-code elimination), so there's zero runtime cost; flip to true
        //  to re-enable the trigger/assign/fire trace in the debug console.
        // static readonly (not const) so the guarded `if (DBG) Dbg(...)` calls
        // aren't compile-time-unreachable (CS0162). Flip to true to enable the
        // DCWriteLine trace; the JIT elides the calls when false in Release.
        static readonly bool DBG = false;
        bool _dbgWorkLogged;
        void Dbg(string s) { try { Buzz?.DCWriteLine("[DrumGrid] " + s); } catch { } }

        // =================================================================
        //  PARAMETERS
        // =================================================================
        //  COLUMN LAYOUT in the pattern editor (left -> right):
        //    [ Trigger 0 .. Trigger 15 ]   global switches  -> the trigger grid
        //    [ Swing  Swing Unit  Swing Phase  Humanize  Master Gain ]  other globals
        //    [ Mute Out 1 .. Mute Out 8 ]  bus mutes (v1.6.0, appended globals)
        //    [ per track: Velocity, Humanize Vel, Command 1, Argument 1, Command 2, Argument 2 ]
        //  (Per-lane wave assignment is GUI-only now, not a pattern column.)
        //
        //  Triggers MUST be globals, not track params: track params are laid
        //  out track-major (T0:all, T1:all, ...), so a track-param Trigger
        //  would interleave with the per-track columns and could never form a
        //  single adjacent block. As 16 distinct globals they sit together at
        //  the far left AND can't collide in parametersChanged (it's keyed by
        //  param), so the trigger-collision recovery is only needed for the
        //  track columns (Velocity + Command/Argument).
        // -----------------------------------------------------------------

        // ---- Trigger grid: 16 global switches, declared FIRST (leftmost). ---
        //  IsStateless -> pattern-only (no rack sliders, Core §25) and re-fires
        //  on consecutive steps (fast hats).
        //  Numbered from 0 to match the host's Track 0..15 (v1.8.2; was "Trig 1".."Trig 16").
        //  NEVER name these "Trig N" again: ReBuzz matches saved parameters by name, and treats
        //  a missing name as a rename in place. "Trig 0".."Trig 15" would overlap the old names,
        //  so an old song's "Trig 1" (lane 0) would land on lane 1. The new names must share
        //  none of the old ones. The C# property names stay Trig1..16.
        [ParameterDecl(Name = "Trigger 0",  IsStateless = true, Description = "Lane 0 hit (1 = trigger)")]  public bool Trig1  { get => false; set => SetTrig(0,  value); }
        [ParameterDecl(Name = "Trigger 1",  IsStateless = true, Description = "Lane 1 hit (1 = trigger)")]  public bool Trig2  { get => false; set => SetTrig(1,  value); }
        [ParameterDecl(Name = "Trigger 2",  IsStateless = true, Description = "Lane 2 hit (1 = trigger)")]  public bool Trig3  { get => false; set => SetTrig(2,  value); }
        [ParameterDecl(Name = "Trigger 3",  IsStateless = true, Description = "Lane 3 hit (1 = trigger)")]  public bool Trig4  { get => false; set => SetTrig(3,  value); }
        [ParameterDecl(Name = "Trigger 4",  IsStateless = true, Description = "Lane 4 hit (1 = trigger)")]  public bool Trig5  { get => false; set => SetTrig(4,  value); }
        [ParameterDecl(Name = "Trigger 5",  IsStateless = true, Description = "Lane 5 hit (1 = trigger)")]  public bool Trig6  { get => false; set => SetTrig(5,  value); }
        [ParameterDecl(Name = "Trigger 6",  IsStateless = true, Description = "Lane 6 hit (1 = trigger)")]  public bool Trig7  { get => false; set => SetTrig(6,  value); }
        [ParameterDecl(Name = "Trigger 7",  IsStateless = true, Description = "Lane 7 hit (1 = trigger)")]  public bool Trig8  { get => false; set => SetTrig(7,  value); }
        [ParameterDecl(Name = "Trigger 8",  IsStateless = true, Description = "Lane 8 hit (1 = trigger)")]  public bool Trig9  { get => false; set => SetTrig(8,  value); }
        [ParameterDecl(Name = "Trigger 9",  IsStateless = true, Description = "Lane 9 hit (1 = trigger)")]  public bool Trig10 { get => false; set => SetTrig(9,  value); }
        [ParameterDecl(Name = "Trigger 10", IsStateless = true, Description = "Lane 10 hit (1 = trigger)")] public bool Trig11 { get => false; set => SetTrig(10, value); }
        [ParameterDecl(Name = "Trigger 11", IsStateless = true, Description = "Lane 11 hit (1 = trigger)")] public bool Trig12 { get => false; set => SetTrig(11, value); }
        [ParameterDecl(Name = "Trigger 12", IsStateless = true, Description = "Lane 12 hit (1 = trigger)")] public bool Trig13 { get => false; set => SetTrig(12, value); }
        [ParameterDecl(Name = "Trigger 13", IsStateless = true, Description = "Lane 13 hit (1 = trigger)")] public bool Trig14 { get => false; set => SetTrig(13, value); }
        [ParameterDecl(Name = "Trigger 14", IsStateless = true, Description = "Lane 14 hit (1 = trigger)")] public bool Trig15 { get => false; set => SetTrig(14, value); }
        [ParameterDecl(Name = "Trigger 15", IsStateless = true, Description = "Lane 15 hit (1 = trigger)")] public bool Trig16 { get => false; set => SetTrig(15, value); }

        void SetTrig(int lane, bool value)
        {
            if ((uint)lane >= LANES) return;
            if (DBG) Dbg($"SetTrig lane={lane} val={value}");
            _pendTrig[lane] = value;     // true = hit, explicit false = rest
            _hasTrig[lane]  = true;

            // Capture this row's Velocity + the two Command/Argument slots for
            // the firing lane straight from each param's pvalue. The trigger is
            // a GLOBAL param consumed in Work; the TRACK setters may not have
            // updated the pending arrays by then (or at all for a pattern cell),
            // so the hit would otherwise use stale data. The sequencer fills
            // every pvalue for the row before any setter runs, so reading here
            // gets the same-row values. Own-lane only, hits only, while playing.
            if (value) CaptureOwnLaneRow(lane);
        }

        void CaptureOwnLaneRow(int lane)
        {
            // Commands are momentary (apply only on their row); default to None
            // each hit unless a cell sets them. Velocity is held. So even when
            // we can't read pvalues, clear the commands but leave velocity.
            _cmd1[lane] = _arg1[lane] = _cmd2[lane] = _arg2[lane] = 0;

            bool playing; try { playing = Buzz?.Playing ?? false; } catch { return; }
            if (!playing) return;

            // Only lanes with a real pattern track have a maintained pvalue slot.
            // Beyond TrackCount the int[256] slot is still 0 (never NoValue-
            // filled); reading it would clobber held velocity to 0 -> silent.
            int tc; try { tc = host?.Machine?.TrackCount ?? 0; } catch { tc = 0; }
            if (lane >= tc) return;

            if (!EnsurePollFields()) return;
            if (_velPV != null)                       // velocity: held
            {
                int vv = _velPV(lane);
                if (vv != _velParam.NoValue) _pendVel[lane] = vv;
            }
            if (_hvelPV != null)                      // humanize-vel: held
            {
                int hv = _hvelPV(lane);
                if (hv != _hvelParam.NoValue) _humanizeVel[lane] = hv;
            }
            _cmd1[lane] = ReadMomentary(_cmd1Param, _cmd1PV, lane);   // commands: per-row
            _arg1[lane] = ReadMomentary(_arg1Param, _arg1PV, lane);
            _cmd2[lane] = ReadMomentary(_cmd2Param, _cmd2PV, lane);
            _arg2[lane] = ReadMomentary(_arg2Param, _arg2PV, lane);
            if (DBG) Dbg($"  capture lane={lane} vel={_pendVel[lane]} c1={_cmd1[lane]}/{_arg1[lane]} c2={_cmd2[lane]}/{_arg2[lane]}");
        }

        static int ReadMomentary(IParameter p, Func<int,int> pv, int lane)
        {
            if (p == null || pv == null) return 0;
            int v = pv(lane);
            return v == p.NoValue ? 0 : v;
        }

        // ---- Other globals (auto-persisted by ReBuzz, Core §39.3) -----------
        //  The swing group is declared together: Swing (amount), Swing Unit
        //  (which note), Swing Phase (which side). Then Humanize, Master Gain.

        [ParameterDecl(Name = "Swing", MinValue = 0, MaxValue = 100, DefValue = 0,
            Description = "0 = straight, 100 ~ 2:1 shuffle. See Swing Unit / Swing Phase.")]
        public int Swing { get => _swing; set => _swing = value; }

        // Note value the swing displaces, taken off the beat grid (TicksPerBeat)
        // so it works at any pattern row resolution: 1/8 shuffles the off-beat
        // eighths (the usual groove), 1/16 shuffles the off-beat sixteenths.
        [ParameterDecl(Name = "Swing Unit", DefValue = 0,
            ValueDescriptions = new[] { "1/8 (shuffle)", "1/16 (hat)" },
            Description = "Note value the swing displaces")]
        public int SwingUnit { get => _swingUnit; set => _swingUnit = value; }

        [ParameterDecl(Name = "Swing Phase", MinValue = 0, MaxValue = 1, DefValue = 0,
            Description = "0 = delay the off-beat (normal), 1 = delay the on-beat (drag)")]
        public int SwingPhase { get => _swingPhase; set => _swingPhase = value; }

        [ParameterDecl(Name = "Humanize", MinValue = 0, MaxValue = 100, DefValue = 0,
            Description = "Random late timing nudge on every hit (0..1/2 tick), non-cumulative")]
        public int Humanize { get => _humanize; set => _humanize = value; }

        [ParameterDecl(Name = "Master Gain", MinValue = 0, MaxValue = 254, DefValue = 100,
            Description = "Gain on the mix (out 0) and all group buses (100 = unity, 200 = +6 dB, 254 = +8.1 dB)")]
        public int MasterGain { get => _masterGain; set => _masterGain = value; }

        // ---- Bus mutes (v1.6.0) — appended AFTER every existing global -------
        //  Held switches (stateful: saved with the song, shown in the parameter
        //  window, usable as pattern columns and MIDI-bindable). Each one
        //  silences every lane routed to that out, on the bus AND in the out 0
        //  mix (v1.6.1; v1.6.0 muted the bus only).
        //  Appending globals changes the parameter layout: see README v1.6.0
        //  for what that means for songs saved with 1.5.x.
        [ParameterDecl(Name = "Mute Out 1", Description = "Mute the lanes routed to out 1 (1 = muted), on the bus and in the out 0 mix")] public bool MuteOut1 { get => _busMute[1]; set => _busMute[1] = value; }
        [ParameterDecl(Name = "Mute Out 2", Description = "Mute the lanes routed to out 2 (1 = muted), on the bus and in the out 0 mix")] public bool MuteOut2 { get => _busMute[2]; set => _busMute[2] = value; }
        [ParameterDecl(Name = "Mute Out 3", Description = "Mute the lanes routed to out 3 (1 = muted), on the bus and in the out 0 mix")] public bool MuteOut3 { get => _busMute[3]; set => _busMute[3] = value; }
        [ParameterDecl(Name = "Mute Out 4", Description = "Mute the lanes routed to out 4 (1 = muted), on the bus and in the out 0 mix")] public bool MuteOut4 { get => _busMute[4]; set => _busMute[4] = value; }
        [ParameterDecl(Name = "Mute Out 5", Description = "Mute the lanes routed to out 5 (1 = muted), on the bus and in the out 0 mix")] public bool MuteOut5 { get => _busMute[5]; set => _busMute[5] = value; }
        [ParameterDecl(Name = "Mute Out 6", Description = "Mute the lanes routed to out 6 (1 = muted), on the bus and in the out 0 mix")] public bool MuteOut6 { get => _busMute[6]; set => _busMute[6] = value; }
        [ParameterDecl(Name = "Mute Out 7", Description = "Mute the lanes routed to out 7 (1 = muted), on the bus and in the out 0 mix")] public bool MuteOut7 { get => _busMute[7]; set => _busMute[7] = value; }
        [ParameterDecl(Name = "Mute Out 8", Description = "Mute the lanes routed to out 8 (1 = muted), on the bus and in the out 0 mix")] public bool MuteOut8 { get => _busMute[8]; set => _busMute[8] = value; }


        // Per-lane wave assignment is NOT a parameter — it lives in the GUI
        // (kept off the pattern grid) and persists via MachineState. The kit is
        // the single source of truth for each lane's source (wavetable slot or
        // kit-file sample); the GUI calls AssignLaneWave to point a lane at a
        // wavetable slot.

        // Called from the GUI (UI thread). slot is 1-based wavetable index,
        // 0 = none.
        public void AssignLaneWave(int lane, int slot)
        {
            if ((uint)lane >= LANES) return;
            if (DBG) Dbg($"AssignLaneWave lane={lane} slot={slot}");
            _kit.AssignWavetableLane(lane, slot);
        }

        // Enumerate non-empty wavetable slots for the GUI's per-lane pickers.
        // 1-based index to match BuildFromWavetable / the old IsWaveNumber
        // convention. UI-thread only.
        public System.Collections.Generic.List<WaveEntry> GetWavetableEntries()
        {
            var list = new System.Collections.Generic.List<WaveEntry>
            {
                new WaveEntry(0, "— none —")
            };
            try
            {
                var waves = Buzz?.Song?.Wavetable?.Waves;
                if (waves != null)
                {
                    for (int i = 0; i < waves.Count; i++)
                    {
                        var w = waves[i];
                        if (w == null || w.Layers == null || w.Layers.Count == 0) continue;
                        string name = string.IsNullOrEmpty(w.Name) ? ("Wave " + (i + 1)) : w.Name;
                        list.Add(new WaveEntry(i + 1, $"{i + 1:00}: {name}"));
                    }
                }
            }
            catch { }
            return list;
        }

        // ---- Track parameters (group 2): Velocity, Humanize Vel + 2 Cmd/Arg ---
        //  Rendered to the right of the global block, grouped per track:
        //  [T0:Vel HumVel Cmd1 Arg1 Cmd2 Arg2][T1:...]...  Velocity and Humanize
        //  Vel are held; the command slots are momentary (apply only on their
        //  row). Track index t == lane t == output slot t+1. (The old dedicated
        //  Pitch column is now command 05.)

        [ParameterDecl(Name = "Velocity", MinValue = 0, MaxValue = 127, DefValue = 127,
            Description = "Per-lane velocity (0..127), held until changed")]
        public void SetVelocity(int value, int track)
        {
            if ((uint)track >= LANES) return;
            _pendVel[track] = value;
        }

        // Per-track velocity humanize (held, like Velocity): random quieter-only
        // drop applied to that lane's hits only, so you can loosen just a snare or
        // one hat. 0 = exact. Re-read at trigger time in CaptureOwnLaneRow.
        [ParameterDecl(Name = "Humanize Vel", MinValue = 0, MaxValue = 100, DefValue = 0,
            Description = "Per-lane random velocity drop (0..1/2), held until changed")]
        public void SetHumanizeVel(int value, int track)
        {
            if ((uint)track >= LANES) return;
            _humanizeVel[track] = value;
        }

        // ValueDescriptions auto-sets Min=0, Max=length-1 and shows names in the
        // pattern editor (Core §9). Argument is a byte 0..254 (255 is the byte
        // NoValue sentinel — Core §9 ceiling); Offset/Reverse treat it as /255
        // so FF=end still holds, FE being the enterable max (~99.6%).
        [ParameterDecl(Name = "Command 1", DefValue = 0, Description = "Effect command, slot 1",
            ValueDescriptions = new[] { "00 None", "01 Delay", "02 Retrig", "03 Offset", "04 Rev+Off", "05 Pitch", "06 Cut" })]
        public void SetCmd1(int value, int track) { if ((uint)track < LANES) { _cmd1[track] = value; ModulateRetrig(track, 0); } }

        [ParameterDecl(Name = "Argument 1", MinValue = 0, MaxValue = 254, DefValue = 0,
            Description = "Argument for command slot 1")]
        public void SetArg1(int value, int track) { if ((uint)track < LANES) { _arg1[track] = value; ModulateRetrig(track, 0); } }

        [ParameterDecl(Name = "Command 2", DefValue = 0, Description = "Effect command, slot 2",
            ValueDescriptions = new[] { "00 None", "01 Delay", "02 Retrig", "03 Offset", "04 Rev+Off", "05 Pitch", "06 Cut" })]
        public void SetCmd2(int value, int track) { if ((uint)track < LANES) { _cmd2[track] = value; ModulateRetrig(track, 1); } }

        [ParameterDecl(Name = "Argument 2", MinValue = 0, MaxValue = 254, DefValue = 0,
            Description = "Argument for command slot 2")]
        public void SetArg2(int value, int track) { if ((uint)track < LANES) { _arg2[track] = value; ModulateRetrig(track, 1); } }

        // Per-row modulation of an in-flight roll — captured HERE, during setter
        // delivery, not in Work (reading per-row track data in Work is stale, the
        // §2 hazard). On the rows a roll passes over, ReBuzz delivers that slot's
        // Command/Argument setters; we apply ONLY the slot whose setter fired.
        //
        // Applying only the firing slot is deliberate: Pitch/Offset/Reverse are
        // "hold" values (the voice keeps the last one — re-applying is harmless),
        // but Cut is a one-shot that arms a countdown. If we re-applied a *held*
        // Cut every time another slot's setter landed, the roll would never end.
        // So each setter touches its own slot; an empty cell sends no setter, so
        // hold-values hold and Cut stays armed exactly once.  (v1.2 Pitch; v1.3
        // Offset / Reverse / Cut. Delay/Retrigger stay trigger-row-only.)
        void ModulateRetrig(int lane, int slot)
        {
            if (!_voices[lane].RetrigActive) return;   // false on the trigger row itself
            int cmd = slot == 0 ? _cmd1[lane] : _cmd2[lane];
            int arg = slot == 0 ? _arg1[lane] : _arg2[lane];
            var v = _voices[lane];
            switch (cmd)
            {
                case CMD_PITCH:   v.SetRetrigPitch(_basePitch[lane] + SignedByte(arg)); break;
                case CMD_OFFSET:  v.SetRetrigOffset(arg / 255f, false); break;
                case CMD_REVERSE: v.SetRetrigOffset(arg / 255f, true);  break;
                case CMD_CUT:     if (arg > 0) v.SetRetrigCut(arg * Math.Max(1, SamplesPerTick() / SUBTICKS_PER_TICK)); break;
                // Delay/Retrigger/None: not meaningful as mid-roll modulation.
            }
        }

        // =================================================================
        //  Track-param pvalue reader (Core §14/§42, Tracker §16)
        // =================================================================
        // Reads the firing lane's OWN same-row track values straight from each
        // param's pvalue store (CaptureOwnLaneRow). This is what makes
        // pattern-cell Velocity/Commands affect the hit: the trigger is a global
        // param consumed in Work, so the track setters can land too late (or not
        // at all for a cell) — reading the pvalue at trigger time gets the row's
        // value. Shape-tolerant: ConcurrentDictionary (<=1826) or int[256] (1827+).
        // Own-lane only (never siblings — that was the load-time clobber), and
        // never while stopped, so Core §14 collisions are a non-issue.
        bool _pollResolved, _pollFailed;
        IParameter _velParam, _hvelParam, _cmd1Param, _arg1Param, _cmd2Param, _arg2Param;
        Func<int,int> _velPV, _hvelPV, _cmd1PV, _arg1PV, _cmd2PV, _arg2PV;

        bool EnsurePollFields()
        {
            if (_pollResolved) return _velPV != null;
            if (_pollFailed)   return false;
            try
            {
                var groups = host?.Machine?.ParameterGroups;
                if (groups == null || groups.Count < 3) { _pollFailed = true; return false; }
                foreach (var p in groups[2].Parameters)
                {
                    switch (p.Name)
                    {
                        case "Velocity":     _velParam  = p; _velPV  = GetPValuesReader(p); break;
                        case "Humanize Vel": _hvelParam = p; _hvelPV = GetPValuesReader(p); break;
                        case "Command 1":  _cmd1Param = p; _cmd1PV = GetPValuesReader(p); break;
                        case "Argument 1": _arg1Param = p; _arg1PV = GetPValuesReader(p); break;
                        case "Command 2":  _cmd2Param = p; _cmd2PV = GetPValuesReader(p); break;
                        case "Argument 2": _arg2Param = p; _arg2PV = GetPValuesReader(p); break;
                    }
                }
                _pollResolved = true;
                return _velPV != null;
            }
            catch { _pollFailed = true; return false; }
        }

        // Tracker §16.3 — detect the pvalues backing shape at runtime; never a
        // bare 'as' cast (silently nulls on type change between builds).
        static Func<int,int> GetPValuesReader(IParameter p)
        {
            var fi = p.GetType().GetField("pvalues",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            if (fi == null) return null;
            object raw = fi.GetValue(p);
            if (raw == null) return null;
            int noVal = p.NoValue;
            if (raw is int[] arr)
                return t => (uint)t < (uint)arr.Length ? arr[t] : noVal;
            if (raw is System.Collections.Concurrent.ConcurrentDictionary<int,int> dict)
                return t => dict.TryGetValue(t, out int v) ? v : noVal;
            if (raw is System.Collections.IDictionary idict)
                return t => idict.Contains(t) ? (int)idict[t] : noVal;
            return null;
        }

        // =================================================================
        //  WORK — multi-out (defining this overload sets MULTI_IO, §12.1)
        // =================================================================
        public bool Work(IList<Sample[]> output, int n, WorkModes mode)
        {
            _workCalls++;
            if (n <= 0) return false;
            if (n > MAX_BLOCK) n = MAX_BLOCK;

            if (DBG && !_dbgWorkLogged)
            {
                _dbgWorkLogged = true;
                var sb = new System.Text.StringBuilder("outputs connected: ");
                for (int c = 0; c < output.Count; c++) sb.Append(output[c] == null ? "." : c.ToString()).Append(' ');
                Dbg(sb.ToString());
            }

            CheckTransport();
            ScheduleEnsureTracks();   // safety net: retries if host.Machine wasn't ready at construction

            // New-row edge via PlayPosition (Tracker §2.3) — not PosInTick.
            int songPos = -1;
            try { songPos = Buzz?.Song?.PlayPosition ?? -1; } catch { }
            bool newRow = songPos != _prevSongPos;
            _prevSongPos = songPos;

            // Fire pending hits on the row edge AND whenever they arrive mid-row.
            // The Modern Pattern Editor writes a row's values during its own Work,
            // one Play call after the tick starts, then forces delivery with
            // SendControlChanges. So the setters land after the Work that saw the
            // row edge. Gating on newRow alone held every hit until the NEXT row:
            // exactly one tick late. Mid-row, the time already elapsed in the row
            // is taken off the hit's delay, so swing and Delay commands stay
            // anchored to the row start.
            // Only while playing: when stopped, pending hits keep the pre-1.5.2
            // behaviour (held until the transport moves) so nothing changes there.
            if (newRow || (_wasPlaying && AnyTrigPending()))
            {
                int elapsed = 0;
                if (!newRow)
                    try { elapsed = Math.Max(0, host?.MasterInfo?.PosInTick ?? 0); } catch { }
                ApplyPendingTriggers(songPos, elapsed);
            }

            // Render and mix only the lanes that actually have something to play.
            // Idle lanes are skipped entirely — no render, no clear, no sum — which
            // is the main saving when the kit is sparse. Out 0 = full mix; outs
            // 1..LANES = group buses. Master Gain scales BOTH (v1.5.3): before, the
            // buses ignored it, so a bus-routed kit was up to 6 dB quieter than the
            // same kit on out 0. We zero the connected output buffers once, then
            // each active, unmuted lane adds into master and its bus in a single pass.
            int er = EngineRate();
            float mgScale = (_masterGain / 100f) * OUT_SCALE;

            var master = output.Count > 0 ? output[0] : null;
            if (master != null)
                for (int i = 0; i < n; i++) { master[i].L = 0f; master[i].R = 0f; }
            for (int g = 1; g <= LANES; g++)
            {
                var ob = (g < output.Count) ? output[g] : null;
                if (ob == null) continue;                       // unconnected (§12.1)
                for (int i = 0; i < n; i++) { ob[i].L = 0f; ob[i].R = 0f; }
            }

            // Output mutes (v1.6.1): a muted out silences its lanes EVERYWHERE,
            // on the group bus and in the out 0 mix, like a mixer channel mute.
            // So the mute is a per-lane gain taken from the lane's routed out and
            // applied before the sum. The gain ramps linearly to its target over
            // ~5 ms. Every lane on one out starts the block from the same stored
            // gain and uses the same step, so they ramp in lockstep; the stored
            // gain is advanced once per block after the lanes are mixed. This does
            // not depend on the bus being connected, because out 0 must follow it.
            float muteStep = 1f / Math.Max(1f, MUTE_RAMP_SEC * er);
            // Snapshot the switches once: a setter landing mid-block must not give
            // the lanes and the stored gain different targets.
            for (int g = 1; g <= MUTE_OUTS; g++) _muteNow[g] = _busMute[g];

            for (int t = 0; t < LANES; t++)
            {
                var v = _voices[t];
                if (!v.Active) continue;                        // nothing to do for this lane

                var tl = _trackL[t]; var tr = _trackR[t];
                v.Render(tl, tr, n, er);

                int g = _laneOut[t];
                var bus = (g >= 1 && g < output.Count) ? output[g] : null;
                if (master == null && bus == null) continue;    // state advanced, nowhere to send

                bool hasMute = g >= 1 && g <= MUTE_OUTS;
                float gain   = hasMute ? _busGain[g] : 1f;
                float target = hasMute && _muteNow[g] ? 0f : 1f;

                if (gain == target)
                {
                    if (target == 0f) continue;                 // fully muted: voice advanced, no sum
                    for (int i = 0; i < n; i++)                 // unity: the plain mix
                    {
                        float l = tl[i] * mgScale, r = tr[i] * mgScale;
                        if (master != null) { master[i].L += l; master[i].R += r; }
                        if (bus    != null) { bus[i].L    += l; bus[i].R    += r; }
                    }
                    continue;
                }

                for (int i = 0; i < n; i++)                     // mid-ramp
                {
                    if (gain < target)      gain = Math.Min(target, gain + muteStep);
                    else if (gain > target) gain = Math.Max(target, gain - muteStep);
                    float k = gain * mgScale;
                    float l = tl[i] * k, r = tr[i] * k;
                    if (master != null) { master[i].L += l; master[i].R += r; }
                    if (bus    != null) { bus[i].L    += l; bus[i].R    += r; }
                }
            }

            // Advance each out's stored gain by this block (same arithmetic as the
            // per-lane ramp above, so the next block starts where the lanes ended).
            for (int g = 1; g <= MUTE_OUTS; g++)
            {
                float target = _muteNow[g] ? 0f : 1f;
                float gain   = _busGain[g];
                if (gain == target) continue;
                float span = muteStep * n;
                _busGain[g] = gain < target ? Math.Min(target, gain + span)
                                            : Math.Max(target, gain - span);
            }
            return true;
        }

        bool AnyTrigPending()
        {
            for (int t = 0; t < LANES; t++)
                if (_hasTrig[t]) return true;
            return false;
        }

        // Apply this row's pending hits, scheduling swing delay on off-beats.
        // elapsed = samples already played in this row (0 on the row edge).
        // Then, for any lane mid-retrigger that did NOT fire this row, read the
        // row's Pitch command and steer the ongoing roll (v1.2).
        void ApplyPendingTriggers(int songPos, int elapsed)
        {
            int spt = SamplesPerTick();
            int subSamples = Math.Max(1, spt / SUBTICKS_PER_TICK);
            for (int t = 0; t < LANES; t++)
            {
                if (!_hasTrig[t]) continue;
                _hasTrig[t] = false;
                if (!_pendTrig[t]) continue;            // explicit 0 = rest

                var snap = _kit.GetSnapshot(t);
                if (snap == null) continue;

                int baseDelay = SwingDelaySamples(songPos, spt) + HumanizeDelaySamples(spt);
                var spec = BuildSpec(t, baseDelay, spt, subSamples);
                spec.DelaySamples = Math.Max(0, spec.DelaySamples - elapsed);
                if (DBG) Dbg($"fire lane={t} vel={_pendVel[t]} pitch={spec.PitchSemis} off={spec.StartOffset:0.00} rev={spec.Reverse} cut={spec.CutSamples} rtg={spec.RetrigInterval}/{spec.RetrigLength}");
                ChokeGroupCut(t);
                _voices[t].Trigger(in spec, snap);
                // Per-row retrigger pitch modulation is captured in the command
                // setters (ModulateRetrig) during setter delivery, not here —
                // reading per-row track data in Work would be stale (§2).
            }
        }

        // Pitch arg encoding (shared with ApplyCmd / ModulateRetrig): 00 = none,
        // 01..7F = +st, 80..FE = -128..-2 st (so -12 = F4).
        static int SignedByte(int arg) => arg < 128 ? arg : arg - 256;

        // Translate a lane's two command slots into a voice TrigSpec. Cmd1 then
        // Cmd2 — the second slot wins on conflicting fields (e.g. two Offsets),
        // independent fields (Pitch + Delay) combine.
        TrigSpec BuildSpec(int lane, int baseDelay, int spt, int subSamples)
        {
            var s = new TrigSpec
            {
                VelGain      = HumanizedGain(_pendVel[lane], lane),
                PitchSemis   = _basePitch[lane],   // kit base tuning; Pitch cmd adds to it
                StartOffset  = 0f,
                Reverse      = false,
                DelaySamples = baseDelay,
                CutSamples   = 0,
                RetrigInterval = 0,
                RetrigLength   = 0,
            };
            ApplyCmd(ref s, _cmd1[lane], _arg1[lane], spt, subSamples);
            ApplyCmd(ref s, _cmd2[lane], _arg2[lane], spt, subSamples);
            return s;
        }

        void ApplyCmd(ref TrigSpec s, int cmd, int arg, int spt, int subSamples)
        {
            switch (cmd)
            {
                case CMD_DELAY:                                   // 01: + arg subticks
                    s.DelaySamples += arg * subSamples;
                    break;
                case CMD_RETRIG:                                  // 02: hi nibble = interval (subticks), lo = ticks
                    int iv = (arg >> 4) & 0xF, len = arg & 0xF;
                    if (iv > 0)
                    {
                        s.RetrigInterval = iv * subSamples;
                        s.RetrigLength   = Math.Max(1, len) * spt;
                    }
                    break;
                case CMD_OFFSET:                                  // 03: forward from arg/255
                    s.StartOffset = arg / 255f; s.Reverse = false;
                    break;
                case CMD_REVERSE:                                 // 04: backward from arg/255
                    s.StartOffset = arg / 255f; s.Reverse = true;
                    break;
                case CMD_PITCH:                                   // 05: signed-byte semitones (00=none)
                    s.PitchSemis += SignedByte(arg);
                    break;
                case CMD_CUT:                                     // 06: stop after arg subticks
                    if (arg > 0) s.CutSamples = arg * subSamples;
                    break;
            }
        }

        // Chord §3/§11 ratio math, recast as an off-beat delay (README "Swing").
        // Swing = delay the off-beat half of each swing-unit pair. The unit is
        // taken off the beat grid (TicksPerBeat) so it works at any pattern row
        // resolution: 1/8 = half a beat in rows, 1/16 = a quarter beat. This is
        // why the old per-row-parity version did nothing on a beat whose hits
        // all sat on the same parity (e.g. eighth-note content on even rows) —
        // there was no neighbour at the opposite parity to displace against.
        int SwingDelaySamples(int songPos, int samplesPerTick)
        {
            if (_swing <= 0 || songPos < 0) return 0;

            int tpb = 4;
            try { tpb = Math.Max(1, host?.MasterInfo?.TicksPerBeat ?? 4); } catch { }
            int rowsPerStep = _swingUnit == 0 ? Math.Max(1, tpb / 2)    // 1/8
                                              : Math.Max(1, tpb / 4);   // 1/16

            // half = 0 on the down-step, 1 on the off-step. Delay the off-step
            // by default; SwingPhase = 1 flips it to a drag feel.
            int half = (songPos / rowsPerStep) & 1;
            bool delayThis = _swingPhase == 0 ? half == 1 : half == 0;
            if (!delayThis) return 0;

            double ratio = 1.0 + _swing / 100.0;                 // 1..2
            double frac  = 2.0 * ratio / (ratio + 1.0) - 1.0;    // 0..0.333 of the unit
            int delay = (int)Math.Round(frac * rowsPerStep * samplesPerTick);
            if (delay < 0) delay = 0;
            return delay;
        }

        // Timing humanize, applied to EVERY hit (not just swung off-beats) on top
        // of any swing/command delay. Late-only: a uniform random push of 0..drift
        // samples, drift = half a tick at 100. Recomputed per hit, so non-
        // cumulative (the grid never drifts).
        int HumanizeDelaySamples(int spt)
        {
            if (_humanize <= 0) return 0;
            int drift = (int)Math.Round(spt * _humanize / 200.0);
            return drift > 0 ? _rng.Next(0, drift + 1) : 0;
        }

        // Velocity humanize: reduce the hit's gain by a random fraction of its own
        // velocity, up to half at 100. Quieter-only (mirrors the late-only timing),
        // proportional so quiet hits stay audible and a hit is never fully muted.
        // Per lane, so only the lanes you set are loosened.
        float HumanizedGain(int vel, int lane)
        {
            int hv = _humanizeVel[lane];
            if (hv <= 0) return vel / 127f;
            int range = (int)Math.Round(vel * hv / 200.0);
            int v = vel - (range > 0 ? _rng.Next(0, range + 1) : 0);
            return (v < 0 ? 0 : v) / 127f;
        }

        void ChokeGroupCut(int firingLane)
        {
            int g = _kit.ChokeGroup(firingLane);
            if (g == 0) return;
            for (int t = 0; t < LANES; t++)
                if (t != firingLane && _kit.ChokeGroup(t) == g)
                    _voices[t].Choke();
        }

        void CheckTransport()
        {
            bool now;
            try { now = Buzz?.Playing ?? false; } catch { now = _wasPlaying; }
            if (_wasPlaying && !now)
                for (int t = 0; t < LANES; t++) _voices[t].StopFade();   // Tracker §3
            _wasPlaying = now;
        }

        int SamplesPerTick()
        {
            try { return Math.Max(1, host?.MasterInfo?.SamplesPerTick ?? 4800); }
            catch { return 4800; }
        }
        int EngineRate()
        {
            try { return Math.Max(8000, host?.MasterInfo?.SamplesPerSec ?? 44100); }
            catch { return 44100; }
        }

        // =================================================================
        //  STATE PERSISTENCE (Core §39 framing)
        // =================================================================
        // v7 (1.7.0): adds a flags byte and an optional LINKED form.
        //   MAGIC, VERSION, kitPath (u16 len + UTF-8), flags (bit0 = Link Kit File),
        //   form (0 = full lanes, 1 = linked), then
        //     full:   WriteLanes (sources incl. embedded audio, names)
        //     linked: int64 kit file length, 32-byte SHA-256, lane names
        //   then 16 bytes of per-lane output routing.
        // Linked is written only when Link Kit File is on AND the live lanes are
        // exactly what the kit file holds (DrumKit.MatchesKitFile); otherwise the
        // full form is written, so a linked song never silently loses an edit.
        // v8 (1.8.0): same layout as v7. Flags bit1 = Store Own Copy. In the full
        // form an embedded lane may be written as WIRE_EMBEDDED_REF (root note +
        // SHA-256, no audio) when another DrumGrid in the song holds that sample
        // (see SHARED SAMPLES below). Readers before 1.8.0 can't read v8; 1.8.0 reads all.
        // v6 and earlier: MAGIC, VERSION, kitPath, lanes, routing (v4+), and v5's
        // trailing humanize byte, which is ignored. Reader accepts v1..v8.
        const uint MAGIC = 0x44475250u;   // "PRGD"
        const byte VERSION = 8;
        const byte FLAG_LINK = 1;
        const byte FLAG_OWN_COPY = 2;
        const byte FORM_FULL = 0, FORM_LINKED = 1;

        // Store the kit file's path in the song instead of the audio (GUI checkbox).
        public bool LinkKitFile { get; set; }

        // v1.8.0: always write this machine's own embedded audio, even for samples
        // another DrumGrid in the song also uses (GUI checkbox). Makes the machine
        // self-contained, e.g. before copying it to another song on its own.
        public bool StoreOwnCopy { get; set; }

        // Set at load when a linked kit file is missing or has changed since the
        // song was saved; shown by the GUI. Cleared by a successful Load Kit.
        public string LinkWarning { get; private set; }

        // A link read from the song whose kit file was missing at load. Written
        // back unchanged on save as long as the lanes haven't been touched, so
        // opening a song while the kit folder is unavailable and saving it does
        // not drop the link. Cleared by Load Kit.
        sealed class UnresolvedLink { public long Length; public byte[] Hash; public string[] Names; public int Rev; }
        UnresolvedLink _unresolved;

        bool KeepUnresolvedLink => LinkKitFile && _unresolved != null && _unresolved.Rev == _kit.Revision;

        // True if the next song save will store only the kit path.
        public bool WillSaveLinked => KeepUnresolvedLink || (LinkKitFile && _kit.MatchesKitFile());

        public byte[] MachineState
        {
            get
            {
                try
                {
                    using var ms = new System.IO.MemoryStream();
                    using var bw = new System.IO.BinaryWriter(ms);
                    bw.Write(MAGIC);
                    bw.Write(VERSION);
                    string kitPath = _kit.ActiveKitPath ?? "";
                    var pb = System.Text.Encoding.UTF8.GetBytes(kitPath);
                    bw.Write((ushort)pb.Length);
                    bw.Write(pb);
                    bw.Write((byte)((LinkKitFile ? FLAG_LINK : 0) | (StoreOwnCopy ? FLAG_OWN_COPY : 0)));

                    byte[] hash = null;
                    bool linked = LinkKitFile && _kit.MatchesKitFile(out hash) && hash != null;
                    if (!linked && KeepUnresolvedLink)
                    {
                        bw.Write(FORM_LINKED);
                        bw.Write(_unresolved.Length);
                        bw.Write(_unresolved.Hash);
                        bw.Write((byte)_unresolved.Names.Length);
                        foreach (var n in _unresolved.Names)
                        {
                            var nb = System.Text.Encoding.UTF8.GetBytes(n ?? "");
                            bw.Write((ushort)nb.Length);
                            bw.Write(nb);
                        }
                    }
                    else if (linked)
                    {
                        bw.Write(FORM_LINKED);
                        bw.Write(new System.IO.FileInfo(kitPath).Length);
                        bw.Write(hash);                 // 32 bytes
                        _kit.WriteLaneNames(bw);
                    }
                    else
                    {
                        bw.Write(FORM_FULL);
                        var plan = BuildSharingPlan();
                        _kit.WriteLanes(bw, plan == null ? null : h => plan.StoresHere(h));
                    }
                    for (int t = 0; t < LANES; t++) bw.Write((byte)_laneOut[t]);   // v4+ routing
                    return ms.ToArray();
                }
                catch { return Array.Empty<byte>(); }
            }
            set
            {
                if (value == null || value.Length < 5) return;
                try
                {
                    using var ms = new System.IO.MemoryStream(value);
                    using var br = new System.IO.BinaryReader(ms);
                    if (br.ReadUInt32() != MAGIC) return;
                    byte v = br.ReadByte();
                    if (v < 1 || v > VERSION) return;      // unknown future version
                    int len = br.ReadUInt16();
                    string kitPath = System.Text.Encoding.UTF8.GetString(br.ReadBytes(len));
                    _kit.SetActiveKitPath(string.IsNullOrEmpty(kitPath) ? null : kitPath);
                    LinkWarning = null;
                    _unresolved = null;

                    if (v >= 7)
                    {
                        byte flags = br.ReadByte();
                        LinkKitFile = (flags & FLAG_LINK) != 0;
                        StoreOwnCopy = (flags & FLAG_OWN_COPY) != 0;
                        byte form = br.ReadByte();
                        if (form == FORM_LINKED)
                            ReadLinked(br, kitPath);
                        else
                            _kit.ReadLanes(br, withNames: true);
                    }
                    else
                    {
                        LinkKitFile = false;
                        StoreOwnCopy = false;
                        if (v >= 2)
                            _kit.ReadLanes(br, withNames: v >= 3);   // self-contained lane state
                        else if (!string.IsNullOrEmpty(kitPath))
                            _kit.LoadFromFile(kitPath);        // v1: reload from file
                    }
                    if (v >= 4)
                        for (int t = 0; t < LANES; t++)
                            _laneOut[t] = Math.Min(LANES, Math.Max(1, (int)br.ReadByte()));
                    // v5's trailing master-humanize byte (if present) is ignored.
                    _kit.PrebuildAll();                    // decode off the audio thread
                }
                catch { /* corrupt — start fresh */ }
            }
        }

        // =================================================================
        //  SHARED SAMPLES (v1.8.0): each distinct embedded sample saved once
        // =================================================================
        // Rule, evaluated by every DrumGrid from the live song at save time so all
        // of them agree: the candidates for a sample are the DrumGrids that hold
        // its bytes and will write their lanes in full (not linked to a kit file).
        // If any candidate has Store Own Copy on, the holder is the first of those
        // by name (ordinal); otherwise the first candidate by name. The holder and
        // every Store Own Copy machine write the audio; the rest write the hash.
        // A sample used by one DrumGrid only is therefore always stored in full.
        sealed class SharingPlan
        {
            public readonly System.Collections.Generic.Dictionary<string, string> Holder = new();
            public string Self;
            public bool OwnCopy;
            public bool StoresHere(byte[] hash)
            {
                if (OwnCopy) return true;
                return !Holder.TryGetValue(SharedSamples.Key(hash), out var h) || h == Self;
            }
        }

        // null = can't see the song: write everything in full (always safe).
        SharingPlan BuildSharingPlan()
        {
            try
            {
                var self = host?.Machine;
                var song = Buzz?.Song;
                if (self == null || song?.Machines == null) return null;
                var plan = new SharingPlan { Self = self.Name, OwnCopy = StoreOwnCopy };
                if (StoreOwnCopy) return plan;

                var best = new System.Collections.Generic.Dictionary<string, (string name, bool own)>();
                bool sawSelf = false;
                foreach (var m in song.Machines)
                {
                    if (m?.ManagedMachine is not PedalDrumGridMachine dg) continue;
                    if (ReferenceEquals(dg, this)) sawSelf = true;
                    if (dg.WillSaveLinked) continue;          // writes no lane audio
                    string name = m.Name ?? "";
                    bool own = dg.StoreOwnCopy;
                    foreach (var key in dg.Kit.HeldSampleKeys())
                    {
                        if (!best.TryGetValue(key, out var cur) ||
                            (own && !cur.own) ||
                            (own == cur.own && string.CompareOrdinal(name, cur.name) < 0))
                            best[key] = (name, own);
                    }
                }
                if (!sawSelf) return null;                    // not in the song (e.g. being cloned): full
                foreach (var kv in best) plan.Holder[kv.Key] = kv.Value.name;
                return plan;
            }
            catch { return null; }
        }

        // GUI summary: (lanes this machine writes as hash only, lanes still missing).
        public (int sharedElsewhere, int missing) SharingSummary()
        {
            int missing = _kit.MissingSharedCount();
            if (WillSaveLinked) return (0, missing);
            var plan = BuildSharingPlan();
            if (plan == null) return (0, missing);
            int n = 0;
            for (int t = 0; t < LANES; t++)
            {
                if (_kit.GetKind(t) != LaneSourceKind.Embedded) continue;
                var h = _kit.LaneSha256(t);
                if (h != null && _kit.LaneHasAudio(t) && !plan.StoresHere(h)) n++;
            }
            return (n, missing);
        }

        // Linked form: reload the lanes from the kit file. Per-lane velocity,
        // pitch and routing are not taken from the file (velocity/pitch ride the
        // track parameters, routing follows in the state), only the sources and
        // choke groups, which are what the hash covered when the song was saved.
        void ReadLinked(System.IO.BinaryReader br, string kitPath)
        {
            long savedLen = br.ReadInt64();
            byte[] savedHash = br.ReadBytes(32);
            string[] names = DrumKit.ReadLaneNames(br);

            if (string.IsNullOrEmpty(kitPath) || !System.IO.File.Exists(kitPath))
            {
                _kit.ClearLanes();
                _kit.SetActiveKitPath(string.IsNullOrEmpty(kitPath) ? null : kitPath);
                _unresolved = new UnresolvedLink { Length = savedLen, Hash = savedHash, Names = names, Rev = _kit.Revision };
                LinkWarning = "Kit file not found: " + kitPath + ". Use Load Kit to relink it.";
                return;
            }
            _kit.LoadFromFile(kitPath);
            _kit.ApplyLaneNames(names);
            try
            {
                var fi = new System.IO.FileInfo(kitPath);
                if (fi.Length != savedLen ||
                    !DrumKit.HashFile(kitPath).AsSpan().SequenceEqual(savedHash.AsSpan()))
                    LinkWarning = "Kit file has changed since this song was saved.";
            }
            catch { }
        }

        // Expose to the GUI.
        public DrumKit Kit => _kit;
        public IBuzzMachineHost Host => host;

        // Output routing (1-based bus, 1..LANES). The GUI reads/writes these.
        public int GetLaneOut(int lane) => (lane >= 0 && lane < LANES) ? _laneOut[lane] : lane + 1;
        public void SetLaneOut(int lane, int outBus)
        {
            if (lane < 0 || lane >= LANES) return;
            _laneOut[lane] = Math.Min(LANES, Math.Max(1, outBus));
        }


        // Kit load/save routed through the machine so per-lane velocity, base
        // tuning (_pendVel/_basePitch) and output routing (_laneOut) round-trip
        // with the kit file. Base tuning is added to every hit; the Pitch command
        // (05) adjusts per row.
        public void LoadKit(string path)
        {
            _kit.LoadFromFile(path);
            LinkWarning = null;
            _unresolved = null;
            for (int t = 0; t < LANES; t++)
            {
                _pendVel[t]   = _kit.GetLaneVelocity(t);
                _basePitch[t] = _kit.GetLanePitch(t);
                int o = _kit.GetLaneOut(t);          // only override when the kit
                if (o >= 1 && o <= LANES) _laneOut[t] = o;   // specifies a bus (pre-v1.5 = 0 -> keep current)
            }
        }

        public void SaveKit(string path)
        {
            for (int t = 0; t < LANES; t++)
            {
                _kit.SetLaneDefaults(t, _pendVel[t], _basePitch[t]);
                _kit.SetLaneOut(t, _laneOut[t]);
            }
            _kit.SaveToFile(path);
            _unresolved = null;
            // With Link Kit File on, take the lanes back from the file just written
            // so they match it exactly (wavetable lanes become the embedded copies
            // the file holds) and the song can store the link. Same audio.
            if (LinkKitFile) LoadKit(path);
        }
    }

    // A wavetable slot option for the GUI per-lane pickers. ToString drives the
    // ComboBox display.
    public sealed class WaveEntry
    {
        public int Index { get; }       // 1-based wavetable slot, 0 = none
        public string Display { get; }
        public WaveEntry(int index, string display) { Index = index; Display = display; }
        public override string ToString() => Display;
    }
}
