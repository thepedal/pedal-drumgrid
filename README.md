# Pedal DrumGrid

A 16-lane multi-out drum-pattern sampler for ReBuzz. The trigger grid is 16
global `Trigger` switches in the pattern editor (type `1` to fire a hit); each lane
can be routed to its own or a shared multi-out for independent processing, plus
per-lane Velocity, per-lane Humanize Vel, and two tracker-style **Command/Argument**
effect columns (v1.1). Samples come from the ReBuzz wavetable (assigned per lane in the
GUI) or from a self-contained `.pdrumgrid.xml` kit with embedded audio.

Status: **v1.8.2** (lanes and triggers numbered 0..15 like the tracks, see below) — **v1.8.1** (wavetable lanes now sound after a song loads, see below) — **v1.8.0** (samples shared by several DrumGrids are saved once per song, see below) — **v1.7.0** (optional kit-file link: the song stores the kit path instead of the audio, see below) — **v1.6.1** (a muted out is now also silent in the out 0 mix) — **v1.6.0** (per-output mutes for outs 1..8; **parameter layout change**, see below) — **v1.5.4** (Master Gain range raised to 254, About command, see below) — **v1.5.3** (Master Gain now also scales the group buses, see below) — **v1.5.2** (trigger timing fix, see below; no parameter or state changes) — **v1.5**: multi-out triggering with **per-lane output routing** (group
several lanes onto one bus), grid-aware swing (`Swing Unit` 1/8 or 1/16),
master `Humanize` (late-only timing on every hit) and **per-track `Humanize Vel`**
(quieter-only velocity scatter on chosen lanes), kit load/save with embedded
samples and per-lane names/velocity/base-tuning, and `MachineState` persistence
are all working in ReBuzz. The two effect command columns (delay / retrigger /
offset / reverse / pitch / cut) and per-row modulation of an in-flight roll (pitch
/ offset / reverse / cut) are in and tested. Follows the project's Core/Build
conventions. The per-lane voice DSP is deliberately simple (linear interpolation,
basic anti-click); a future pass could lift Tracker's interpolation table and
deferred-trigger fade-cross (Tracker §4.2, §10).

---

## Architecture decisions (and where they come from)

| Decision | Rationale (notes ref) |
|---|---|
| Trigger grid = **16 global switches** (`Trigger 0..15`), one per lane | Track params are laid out track-major, so a track-param trigger interleaves with the per-track columns and can't form one adjacent block. As distinct globals the triggers sit together at the far left (Core §9 `bool`→Switch; §25 `IsStateless` = pattern-only) and **can't collide** in `parametersChanged`. Velocity + the Command/Argument columns stay track params → grouped per-track on the right. |
| Column order: `[Trigger 0..15][Swing  Swing Unit  Swing Phase  Humanize  Master Gain][Mute Out 1..8][per-track: Velocity  Humanize Vel  Command 1  Argument 1  Command 2  Argument 2]` | Globals render before the track section (Roster song-authoring facts). Triggers declared first → leftmost; wave assignment and output routing are GUI-only (not columns). The machine **auto-initialises to 16 pattern tracks** (UI-thread, one-shot, bump-up-only) so all per-lane columns are present out of the box — no manual "add track" step. |
| **Multi-out** via the `IList<Sample[]>` Work overload | Defining that overload sets `MULTI_IO` automatically (Tracker §12.1). Out 0 = full mix; outs 1..N = **group buses**; Master Gain scales all of them (v1.5.3) (Tracker §12.3). Each lane sums into one bus (default lane *i* → out *i*+1) and several lanes can share a bus (e.g. all hats → out 3). Routing is GUI-set and saved in both the kit and `MachineState`. `Work` renders/mixes only **active** lanes — idle lanes are skipped entirely. |
| `OutputCount = LANES + 1` declared up front (static headroom) | Auto-syncing `OutputCount` to track count crashes on song reload when a saved connection references a channel ≥ current count (Tracker §12.2). Unconnected slots are `null` and cost nothing. |
| **Velocity + Commands read from the firing lane's pvalue at trigger time** | The trigger is a global param consumed in `Work`; the track setters can land too late to affect the same-row hit (pattern cells looked like they did nothing). Fix: in `SetTrig`, read the firing lane's **own** Velocity and Command/Argument pvalues (Tracker §16.3) — the sequencer fills all row pvalues before any setter runs. Velocity is **held** (kept on `NoValue`); commands are **momentary** (None when `NoValue`). `Humanize Vel` is a second **held** track param read the same way, so velocity scatter can be set on individual lanes (just a snare, one hat) rather than globally. Guards: only while `Buzz.Playing`, and only for `lane < TrackCount` (beyond the real track count the `int[256]` slot is still `0`, not `NoValue`, and would clobber the held velocity to 0 → silent lane). Same-row multi-lane hits each read their own pvalue, so Core §14 collisions don't matter. |
| Per-lane **wave assignment is GUI-only**, persisted in `MachineState` | Kept off the pattern grid so the trigger block butts against the per-track section. The GUI's 16 per-lane pickers point each lane at a wavetable slot; the kit is the single source of truth and its full per-lane state (wavetable slot or file path) is serialised in `MachineState` (Core §39), since non-parameter state isn't auto-persisted. |
| **Swing** = per-step trigger *delay*, not a step clock | DrumGrid doesn't own a step clock — triggers arrive from pattern rows. So swing delays off-beat steps using sub-tick scheduling (Tracker §7.7 note-delay machinery), reusing Chord's ratio math (Chord §3, §11) recast as a delay. See "Swing" below. |
| Non-parameter state framed in `byte[]` `MachineState` (v8) | Magic+version+length-prefixed framing (Core §39.1). Holds the kit reference, full per-lane source state (embedded audio + names) and per-lane **output routing**. Swing / Humanize / Master Gain are ordinary ReBuzz-persisted *parameters* (not in `MachineState`); wave assignment and routing aren't parameters, so they live here. v7 (1.7.0) adds a flags byte and an optional *linked* form that stores the kit path, file length and SHA-256 instead of the lane audio (see *Kit-file link*). v8 (1.8.0) lets an embedded lane be saved as a hash when another DrumGrid in the song saves that sample (see *Shared samples*). The reader version-tolerates v1..v8 (missing fields default). |
| GUI base class = `FrameworkElement` (if custom-painted) | `UserControl`'s template silently overpaints `OnRender` (Core §26.7). The kit/swing panel is control-composed, so it can stay `UserControl`; the optional lane meters/grid preview must be `FrameworkElement`. |

### Open choices you may want to change
- **Lane count.** Scaffold uses `LANES = 16` (→ `OutputCount = 17`), matching
  Tracker's `MAX_VOICES`. Drop to 8 if you want a tighter grid.
- **Per-step columns.** 16 global `Trigger` switches + per-lane `Velocity`
  (byte 0–127), `Humanize Vel`, and two `Command`/`Argument` effect columns
  (v1.1, see below). Per-row pitch is now command `05` (the dedicated Pitch
  column was removed). v1.5 was meant to be the last release with breaking parameter
  changes; v1.6.0 appends eight `Mute Out` globals (existing parameters keep
  their names and order; see Output mutes below).
- **Voicing per lane.** Scaffold = 1 voice/lane with deferred re-trigger
  fade-cross + choke groups (the drum-machine model). A small voice pool per
  lane (for overlapping tom tails) is a later option.

---

## `.pdrumgrid.xml` kit file

A kit bundles, per lane: a sample source and lane defaults (velocity, pitch,
choke group, root note). **Save Kit embeds the actual audio** (PCM/float WAV,
base64) so a kit is fully self-contained — no external files or wavetable slots
needed to share or reload it. The embed keeps each sample's **native bit depth
and sample rate** (16/24/32-bit int or 32-bit float) rather than flattening to
16-bit, so high-resolution sources aren't degraded. Three source kinds are
understood on load:

```xml
<?xml version="1.0" encoding="utf-8"?>
<PedalDrumGrid version="2" name="808 Core">
  <!-- embedded: what Save Kit writes — audio baked in (base64 WAV, native format) -->
  <Lane index="0" name="Kick">
    <Sample kind="embedded" rootNote="60">UklGRiQAAABXQVZF…(base64)…</Sample>
    <Defaults velocity="127" pitch="0" chokeGroup="0" out="1" />
  </Lane>
  <!-- file: reference a wav on disk (relative to the .pdrumgrid.xml, then absolute) -->
  <Lane index="1" name="Snare">
    <Sample kind="file" path="samples/808/snare.wav" rootNote="60" />
    <Defaults velocity="110" pitch="0" chokeGroup="0" out="2" />
  </Lane>
  <!-- wavetable: reference a ReBuzz wavetable slot (1-based) -->
  <Lane index="2" name="CH">
    <Sample kind="wavetable" waveIndex="7" />
    <Defaults velocity="90" pitch="0" chokeGroup="1" out="3" />
  </Lane>
</PedalDrumGrid>
```

- `kind="embedded"` — base64 PCM/float WAV, decoded at load. The output of
  Save Kit (it encodes each lane's in-memory snapshot via `WavWriter` at the
  source's native bit depth / sample rate, whatever the lane's original source).
  Self-contained.
- `kind="file"` — PCM wav read at load (`WavReader`); for non-wav, import into
  the wavetable first and use `wavetable`.
- `kind="wavetable"` — `waveIndex` is a 1-based ReBuzz wavetable slot, read live
  via `GetDataAsFloat` (Tracker §7.1).
- `Defaults` round-trip per-lane **velocity** and **base tuning** (captured from
  `_pendVel`/`_basePitch` on save, re-applied on load). The base tuning is added
  to every hit on the lane; the per-row Pitch command (`05`) adjusts on top of it.
  Also **chokeGroup** (lanes sharing a non-zero group cut each other — hi-hats),
  and **out** — the lane's output bus (1-based), so a kit remembers its routing
  (e.g. all hats → out 3) and you don't re-set it on every load. On load a lane's
  routing is applied only when the kit specifies `out`; a pre-v1.5 file (no `out`)
  leaves the current routing untouched. Routing also persists in `MachineState`
  with the song independently, so both paths keep it.
- The per-lane **`name`** is captured from the wavetable wave when you assign a
  lane (or the file name for `file` lanes), is editable in the GUI, and persists
  in both the kit file and `MachineState`.
- Save Kit always **embeds**; it's non-destructive (the live lanes keep their
  wavetable/file links, only the file gets the baked audio).

Snapshots are pre-built on the UI thread after load (`PrebuildAll`) so the first
hit never decodes on the audio thread (M1 §2).

The kit's full per-lane state — including embedded audio, names and output
routing — is also serialised in `MachineState`, so a song that uses an embedded
kit stays self-contained on reload (no missing samples). Velocity/pitch stay with
the track params in the song (ReBuzz-persisted) to avoid duplicate persistence
(PedalTracker §13.1); the kit *file* is where velocity round-trips.

Per-lane wavetable assignment is done in the **GUI** (16 pickers, populated from
the current wavetable). Picking a slot points that lane at the wavetable; Save
Kit then bakes its audio into the manifest.

---

## Swing (reusing Pedal Chord's ratio math)

Chord computes a long/short split of a step pair with the invariant
`long + short == 2·Speed`, which keeps average tempo locked at every swing value
(Chord §3.1, §11.3). DrumGrid doesn't generate steps — the pattern does — so the
same ratio is applied as a **delay on the off-beat step**:

```
ratio = 1 + Swing/100                   // 0..100  ->  1.0..2.0
frac  = 2*ratio/(ratio+1) - 1           // 0 at Swing 0, 1/3 at Swing 100
delaySamples = frac * rowsPerStep * MasterInfo.SamplesPerTick
```

The swing operates on a **swing unit** taken off the beat grid, not on raw
pattern rows. `Swing Unit` = 1/8 or 1/16; from `MasterInfo.TicksPerBeat` (rows
per beat) that becomes `rowsPerStep = TPB/2` (1/8) or `TPB/4` (1/16). Each pair
of swing units is one on-step + one off-step; the off-step's hits are delayed by
`frac` of a unit (up to a 2:1 triplet at Swing 100). `Swing Phase` flips which
half is delayed (1 = drag).

This grid-relative form is the v1.4 fix for swing reading as "no effect": the old
version keyed the off-beat off raw **row parity**, so a beat whose hits all sat on
the same parity (eighth-note content on even rows) got a uniform shift with no
neighbour to displace against — straight in, straight out. Choosing the unit off
the beat grid means 1/8 shuffles the eighths and 1/16 the sixteenths regardless of
the pattern's row resolution. Off-beat selection uses `Song.PlayPosition`
(Tracker §2.3); the delay is realised with the sub-tick note-delay countdown
(Tracker §7.7) — the hit is staged with `DelaySamples` and fired inside `Work()`
when the countdown reaches 0. Because it's a per-trigger delay rather than a step
clock, it's tempo-locked and independent of the Sub-Tick Timing setting by
construction (Chord §11.3) — no `SubTickInfo` read at all.

---

## Trigger timing (v1.5.2)

Hits used to fire only on the **row edge**, the first `Work()` that sees
`Song.PlayPosition` change. The Modern Pattern Editor doesn't deliver a row's
values before that `Work()`. It plays the window `[previous, current)` in its own
`Work()`, one Play call into the tick, and then forces delivery with
`SendControlChanges`. So the `Trig` setters arrived after the row edge, and every
hit waited for the *next* row: **exactly one tick late** (measured: +1.003 tick at
126 BPM / 48 kHz, while native synths fed from the same editor land about 6 ms
after the tick).

v1.5.2 fires pending hits on the row edge **or** in the first `Work()` after they
arrive while playing. When it fires mid-row it subtracts the samples already played
in the row (`MasterInfo.PosInTick`) from the hit's delay (swing + humanize + Delay
command, clamped at 0). Swing and Delay therefore still count from the row start,
and a hit now lands within about one audio chunk of its row, like the native
machines.

**Compatibility.** No parameter, `MachineState` or kit-format change, so songs and
kits from any earlier version load unchanged. When setters arrive on the row edge
the behaviour is identical to before. While stopped, pending hits are still held
until the transport moves, as before. The only audible change: drums in existing
songs play one tick earlier, which is where they were written.

---

## Master Gain on the group buses (v1.5.3)

Master Gain used to scale only out 0. Outs 1..16 were fixed at unity, so a kit
played through its group buses ignored the parameter: at Master Gain 200 the
buses were 6 dB below out 0. Songs converted from SampleGrid by `sg2dg.py` were
hit hardest, because the converter normalises every lane's Velocity to the
loudest lane and puts the common factor in Master Gain.

v1.5.3 applies Master Gain to out 0 and to every bus.

**Compatibility.** No parameter, `MachineState` or kit-format change. Out 0 is
unchanged. Bus levels change only where Master Gain is not 100: they move by
the Master Gain amount (+6 dB at 200), so trim downstream gains or compressor
thresholds that were set against the old bus level.

---

## Master Gain range and About (v1.5.4)

**Master Gain now runs 0..254** (was 0..200); 100 is still unity, 200 is +6 dB
and 254 is +8.1 dB. 254 is the ceiling for a byte parameter because 255 is the
no-value sentinel. The extra range lets a SampleGrid conversion that needs more
than 2.0 (e.g. 2.25 = Master Gain 225) reach its original level.

**About...** in the machine's right-click menu (Machine View) shows the version,
the path of the dll ReBuzz actually loaded and that file's timestamp, so a stale
deploy is easy to spot. The version lives in one constant,
`PedalDrumGridMachine.Version`.

**Compatibility.** Same parameters in the same order; only one maximum changed.
No `MachineState` or kit-format change. A song saved with Master Gain above 200
will be out of range for v1.5.3 and earlier.

---

## Output mutes (v1.6.0, v1.6.1)

Eight new global switches, **Mute Out 1 .. Mute Out 8**, one per group bus on
outs 1..8. They are ordinary held parameters: saved with the song, shown in the
parameter window, usable as pattern columns (1 = mute, 0 = unmute) and
MIDI-bindable. Outs 9..16 have no mute.

- A mute silences every lane routed to that out, **on the bus and in the out 0
  mix** (v1.6.1), like a mixer channel mute. v1.6.0 muted the bus only. It works
  whether or not the bus itself is connected, so it also serves as a group mute
  when only out 0 is wired.
- Lanes routed to outs 9..16 are never muted. Voices keep playing underneath, so
  unmuting mid-sample lets the tail through.
- The gain ramps over about 5 ms each way, so toggling never clicks.

Column order is now `[Trigger 0..15][Swing  Swing Unit  Swing Phase  Humanize
Master Gain][Mute Out 1..8][per-track ...]`.

**Compatibility: this changes the parameter layout.** The mutes are appended
after Master Gain, so there are 29 globals instead of 21. Values and patterns
load by name on a ReBuzz with the load-by-name fixes (ReBuzz PRs #224 and #230).
The Modern Pattern Editor stores track columns by a flat index that depends on
the global count, so on a ReBuzz **without** the saved-parameter-layout fix for
the editor, a 1.5.x song's per-track columns land on the wrong parameters or
fail to load. Open old songs on a patched ReBuzz, check the track columns, then
save. Do not save a song that loaded with shifted columns: the shift becomes
permanent. No `MachineState` or kit-format change. Songs saved with 1.6.0 do not
load in 1.5.x.

---

## Lane and trigger numbering (v1.8.2)

Lanes, triggers and tracks now share one number, 0..15: `Lane 0` in the GUI is
`Trigger 0` and `Track 0` in the pattern editor. Before, lanes and triggers
counted from 1 while ReBuzz counts tracks from 0. Outputs keep their numbers
(out 0 is the full mix, `Mute Out 1..8` are unchanged), so by default Lane 0
goes to Out 1.

The columns are called `Trigger`, not `Trig`, on purpose. ReBuzz matches a
song's saved parameters by name and treats a name that no longer exists as a
rename in place. `Trig 0..15` would overlap the old `Trig 1..16`, and an old
song's `Trig 1` would load one lane too high. `Trigger 0..15` shares no name with
the old set, so every column stays where it was.

**Compatibility.** Same parameters, types and order; no `MachineState` or
kit-format change. Songs and kits load as before, and songs saved with 1.8.2
load in 1.8.1. Two things that look parameters up by name need attention:
patterns exported to XML by the Modern Pattern Editor before 1.8.2 (rename
`Trig n` to `Trigger n-1` in the file), and any other machine that stores a
`Trig` column of a DrumGrid as its target by name (assign it again).

---

## Kit-file link (v1.7.0)

By default a DrumGrid stores every lane's audio in the song, so the song is
self-contained. That audio is large: a 16-lane kit of 48 kHz stereo one-shots is
several MB, it is base64-encoded twice on the way into a `.bmxml` (machine state
inside the host's `<Data>`), and a pair of DrumGrids sharing a kit stores it twice.

**Link kit file (don't store audio in song)**, a checkbox next to the kit buttons,
makes the song store only the kit file's path, its length and a SHA-256 of it,
plus the lane names and output routing (a few hundred bytes). On load the lanes
are read back from that file.

- **Only when nothing would be lost.** The linked form is written only if the
  live lanes are exactly what the kit file holds (same kind, choke group, root
  note and audio bytes per lane). Assign a wavetable wave to a lane after loading
  the kit and the next save stores the audio again; the status line under the
  buttons says which the next save will do. Renaming a lane does not break the
  link (names are stored in the song).
- **Save Kit with the link on** reloads the lanes from the file just written, so
  wavetable lanes become the file's embedded copies (same audio) and the song can
  link to it.
- **Missing file.** The lanes load empty and the GUI shows a warning; Load Kit
  relinks. Saving the song in that state keeps the original link (as long as no
  lane was changed), so opening a song while the kit folder is unavailable does
  not drop it.
- **Changed file.** The song plays what the file holds now and the GUI warns that
  the file changed since the song was saved.
- **Trade-off.** A linked song depends on the kit file. Keep kit files with the
  project, and turn the link off before sending a song to someone else.

**Compatibility.** Songs saved with 1.6.x and earlier load unchanged (the link is
off). A song saved with 1.7.0 does not load its kit in older versions (they
reject state version 7 and start with an empty kit). No parameter or kit-format
change.

## Wavetable lanes after loading a song (v1.8.1)

Up to 1.8.0, lanes assigned to wavetable waves were silent after opening a
`.bmxml` song until each lane was reassigned. ReBuzz's loader
(`BMXMLFile.LoadSongData`) creates the wavetable slots and their layers, with
their lengths, before it initialises machines, but allocates and fills the sample
data afterwards. DrumGrid built its wavetable lanes from `MachineState` during
machine init, read a full-length buffer of silence, and cached it.

1.8.1 subscribes to `IWavetable.WaveChanged`, which the loader raises as each wave
finishes loading, and rebuilds the lanes that use that slot. The new sample is
built on the notifying thread and swapped in, so the audio thread never rebuilds
and playing hits are not cut. The same hook means replacing or editing a wave in
the wavetable now updates its lanes straight away (previously the machine had to
be reloaded). The subscription holds the machine weakly and removes itself once
the machine is gone.

Embedded and file lanes were never affected. No parameter, `MachineState` or
kit-format change.

## Shared samples (v1.8.0)

When several DrumGrids in a song use the same sample (an A/B pair on one kit, or
two kits that share most of their lanes), 1.8.0 saves the audio once. Samples are
matched per lane by the SHA-256 of their WAV bytes, so partial overlaps count too.
In `amanita_aliena_26` the eight DrumGrids have 128 lanes but only 48 distinct
samples: about 19 MB in the song instead of 55.6 MB.

- **Who saves what.** At save time every DrumGrid looks at the DrumGrids in the
  song. For each sample, one of the machines that has it saves the audio: the first
  by machine name, or the first by name among those with *Store own copy of
  samples* ticked. The others save the sample's hash. A sample only one DrumGrid
  uses is always saved in full, so a song with one DrumGrid saves as before.
  Machines saving a kit-file link (v1.7.0) save no audio, so they are never chosen.
- **Loading.** Every DrumGrid publishes the samples it holds to a store shared by
  all DrumGrids in the session; a lane that has only a hash takes its audio from
  there. Load order doesn't matter: a lane waits until the machine holding its
  sample has loaded.
- **In memory every lane has its audio.** Sharing only affects what is written
  to the song file. Deleting or renaming a DrumGrid just changes who saves a
  sample at the next save.
- **Taking a machine out of the song.** A DrumGrid saved with hash-only lanes
  needs the holder machine. Copied into another song or saved as a template on
  its own, it works in the same ReBuzz session (the shared store still has the
  samples) but not in a new one. Tick **Store own copy of samples** first to make
  it self-contained. A lane whose sample can't be found shows a warning in the
  GUI and stays silent.
- The status line under the kit buttons says how many lanes are saved by another
  DrumGrid, and warns about missing shared samples.

**Compatibility.** Songs saved by any earlier version load unchanged. A song
saved by 1.8.0 can't be read by DrumGrid 1.7.0 or earlier. No parameter or
kit-format change.

## Humanize (timing + velocity)

Two independent, non-cumulative randomisers, both recomputed fresh per hit so
neither drifts the grid:

- **`Humanize`** (global) — a late-only timing nudge applied to **every** hit,
  `0..1/2` tick at 100, on top of any swing/command delay. It's separate from
  swing: it works with Swing at 0, and it scatters on-beat hits too (unlike the
  swing delay, which only moves the off-beat).
- **`Humanize Vel`** (per-track, held) — a quieter-only random velocity drop,
  up to half the hit's velocity at 100, proportional so quiet hits stay audible
  and a hit is never fully muted. Being a per-track column means you can loosen
  just a snare or one hat while the rest stay exact. Read the same held way as
  Velocity (at trigger time, from the firing lane's pvalue).

---

## Effect commands (v1.1)

Each track has **two** `Command`/`Argument` slots per row. Both apply to that
row's hit, processed slot&nbsp;1 then slot&nbsp;2; on a conflicting field (e.g.
two Offsets) the second slot wins, independent fields (e.g. Pitch + Delay)
combine. Commands are **momentary** — they affect only the row they're on
(None when the pattern cell is empty), unlike the **held** Velocity column.

| Code | Command | Argument |
|---|---|---|
| `00` | None | — |
| `01` | Delay | subticks to delay this hit |
| `02` | Retrigger | hi nibble = interval (subticks), lo nibble = length (ticks) |
| `03` | Offset | start point, `00`=start … `FF`=end |
| `04` | Reverse + offset | start point (plays backwards from there) |
| `05` | Pitch | signed semitones: `00`=none, `01..7F`=+1..+127, `80..FE`=−128..−2 (so −12 = `F4`) |
| `06` | Cut | subticks after which the hit is cut |

**Sub-tick unit.** Delay / Retrigger interval / Cut are measured in a **fixed**
`1/12`-of-a-tick grid (`SUBTICKS_PER_TICK = 12`), *independent* of the engine's
Sub-Tick-Timing setting, so the same argument behaves identically with it on or
off. The voice schedules them sample-accurately (`subSamples = SamplesPerTick /
12`); Retrigger length is `lengthTicks × SamplesPerTick`.

**Argument is a byte (`00..FE`).** `FF` (255) is the byte `NoValue` sentinel
(Core §9 ceiling), so it can't be entered; Offset/Reverse map `arg/255` so the
"`FF`=end" model still holds and the enterable max `FE` lands at ~99.6 %. The
**Command** column uses `ValueDescriptions` so it shows the names above and
auto-ranges to `0..6`.

The voice (`Voice.cs`) gained start-offset, reverse playback (`_dir`), a
scheduled-cut countdown, and sample-accurate retrigger (silent gaps preserved
when the sample is shorter than the interval).

**Steering a roll from later rows (v1.2–v1.3).** While a retrigger is in flight,
a command in either slot on a pass-over row modulates the roll, applied to the
*next* re-fire: **Pitch** (`05`), **Offset** (`03`) and **Reverse** (`04`) change
the character of each subsequent hit (arpeggios, sample-walks, backward rolls),
and **Cut** (`06`) ends the roll that many subticks later. The per-row value is
captured in the command **setters** (during setter delivery, not in `Work` — same
reason as the §2 velocity capture), and only the slot whose setter fired is
applied: Pitch/Offset/Reverse are *hold* values (kept until changed — an empty
cell sends no setter), whereas Cut is a one-shot, so re-applying a held Cut from
another slot's setter must be avoided or the roll would never end. Steps are
discrete (they land on the next retrigger boundary) and per-row in granularity.
Delay (`01`) and Retrigger (`02`) stay trigger-row-only.

---

| File | Contents |
|---|---|
| `PedalDrumGrid.csproj` | Fully compliant with Build §1.2 (net10, UseWPF, no pdb/deps, NoWarn) + deploy to `Gear\Generators` (Build §1.3). |
| `SharedSamples.cs` | Process-wide, content-addressed store of embedded lane audio (weak references) and the queue of kits waiting for a shared sample (v1.8.0). |
| `PedalDrumGrid.cs` | Machine: params (trigger grid + globals + per-track Velocity/Humanize Vel/Command/Argument), setters with collision recovery, per-row command capture + translation, multi-out `Work` with per-lane routing and active-lane-only mixing, swing-as-delay, timing humanize, transport stop, `MachineState`, GUI factory. |
| `Voice.cs` | Per-lane sample voice: linear-interp playback, velocity gain, deferred re-trigger fade, choke, start offset, reverse, scheduled cut, sample-accurate retrigger with live per-row modulation (`SetRetrigPitch`/`SetRetrigOffset`/`SetRetrigCut`). Stops rendering once faded out so choked/cut tails don't read silently. |
| `DrumKit.cs` | `.pdrumgrid.xml` load/save (incl. per-lane velocity/pitch/choke/output routing), wavetable snapshot via `GetDataAsFloat`, lane source resolution. |
| `Gui.cs` | Embedded param-window GUI: kit load/save, per-lane wave pickers, per-lane output-bus pickers. |

## Build / deploy
Compliant per Build §1: `net10.0-windows`, `UseWPF=true`, `DebugType=none`,
`DebugSymbols=false`, `GenerateDependencyFile=false`, `NoWarn=MSB3277`.
`AssemblyName = "Pedal DrumGrid.NET"` (the `.NET` suffix routes it to the managed
loader — Build §2). Post-build copies the dll to
`C:\Program Files\ReBuzz\Gear\Generators\`.
