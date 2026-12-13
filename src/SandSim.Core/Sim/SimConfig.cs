using System;
using System.IO;
using System.Reflection;
using System.Text.Json;
using SandSim.Core.Materials;

namespace SandSim.Core.Sim;

/// <summary>Solver constants from Data/sim.json (not material data).</summary>
public sealed class SimConfig
{
    /// <summary>M6c: the M6b settings of every speed trade made in M6c (the "realism dial" turned back up). Tests that
    /// check a physical number closely use it; Jon can use it in the workbench.</summary>
    public SimConfig HighFidelity()
    {
        ParticlesAcrossProjectile = 4; Cfl = 0.4f; SoundSpeedStepFactor = 0.25f; BondIterations = 4; ParticleBudget = 20000;
        EventMaxParticleTimeS = 0.005f; EventEndEnergyFraction = 0; VapourMaxSpeedMs = 0; VapourMaxTempK = 0;
        DebrisFoldMassKg = 0; MaxLooseBodies = 0;
        GasFreeMolecularDensity = 0;
        // Dust job: every fragment stays a rigid body, as in M6b (no fragment-to-dust; dust settling, fires and
        // condensation are unchanged). The HiFi tests compare component health, and dust is not counted as part of the
        // component it came from (a fragment body was).
        DustMaxMassKg = 0;
        return this;
    }

    // ---- claude-v2-c: C core kernels (libsandsim_c). Each is on by default and falls back to the C# code when the
    // library is missing; SANDSIM_CFG="CThermal=False" etc. runs the C# kernel instead (comparison runs, tests).
    /// <summary>Thermal conduction / gas exchange / radiation in C (bit-identical to the C# loop).</summary>
    public bool CThermal { get; set; } = true;
    /// <summary>Loose granular / liquid motion: the per-step scan and sort in C (same order and results).</summary>
    public bool CLoose { get; set; } = true;
    /// <summary>Gas: face fluxes (and the passes added later) in C (same floats as the C# scatter path).</summary>
    public bool CGas { get; set; } = true;
    /// <summary>Event solver: the contact pair search and the Verlet-list filter in C (same pairs, same order).</summary>
    public bool CContacts { get; set; } = true;
    /// <summary>Event solver: bond preparation, the bond and contact passes (strips and edges) and the bond-failure test
    /// in C (same floats; releases of pinned ends call back into the C# TryRelease).</summary>
    public bool CSolve { get; set; } = true;
    /// <summary>Component health: the grid pass of AggregateComponents (frames, reports) in C (same sums).</summary>
    public bool CHealth { get; set; } = true;
    /// <summary>Dust: the settling kernel (move toward gravity, deposit on surfaces) in C (same floats).</summary>
    public bool CDust { get; set; } = true;

    public float SlabDepthM { get; set; } = 0.01f;
    public int TileCells { get; set; } = 4;
    public int MaxRung { get; set; } = 4;
    /// <summary>M6c speed default 2 (was 4: "realism dial"; HighFidelity() restores 4).</summary>
    public float ParticlesAcrossProjectile { get; set; } = 2;
    public float FineCorridorProjectileWidths { get; set; } = 2;
    public float FineCorridorMinM { get; set; } = 0.04f;
    public int MaxLiveParticles { get; set; } = 250000;
    public int MaxEventSubSteps { get; set; } = 400000;
    /// <summary>Particle sub-step CFL. M6c speed default 0.6 (was 0.4).</summary>
    public float Cfl { get; set; } = 0.6f;
    /// <summary>Weight of the sound speed in the particle sub-step (h = Cfl S / (v + factor c)). 1 = a stress wave
    /// crosses at most Cfl of a particle per sub-step (the M1-M6 setting). 0.25 (M6b, speed): the bond solver's
    /// iterations still carry the load through the bonds each sub-step, momentum is exact and every impulse is
    /// dissipative, so the audit is unchanged; wave timing inside a piece is coarser.</summary>
    /// M6c speed default 0.1 (was 0.25).
    public float SoundSpeedStepFactor { get; set; } = 0.1f;
    /// <summary>Bond/contact solver iterations per sub-step. M6c speed default 2 (was 4).</summary>
    public int BondIterations { get; set; } = 2;
    public float ContactFraction { get; set; } = 0.95f;
    /// <summary>Longest an event stays in particle mode before its leftovers are handed off regardless (sim s). M6c speed
    /// default 2 ms (was 5 ms): moving pieces become bodies and hit again as new events; slow leftovers settle.</summary>
    public float EventMaxParticleTimeS { get; set; } = 0.002f;
    /// <summary>M6c: an event hands off once its moving particles keep less than this fraction of the impact's kinetic
    /// energy (0: off), but not before <see cref="EventEndMinTimeS"/> of particle mode.</summary>
    public float EventEndEnergyFraction { get; set; } = 0.01f;
    public float EventEndMinTimeS { get; set; } = 2e-4f;
    /// <summary>M6c: hit vapour enters the gas field no faster than this (m/s; 0: no cap). See ReleaseVapourParticle.</summary>
    public float VapourMaxSpeedMs { get; set; } = 3000;
    /// <summary>M6c: hit vapour enters the gas field no hotter than this (K; 0: no cap); the excess is booked as radiated.</summary>
    public float VapourMaxTempK { get; set; } = 8000;
    /// <summary>M6c: loose slow-layer bodies lighter than this come to rest at once (kg; 0: off). See FoldDebris.</summary>
    public float DebrisFoldMassKg { get; set; } = 1e-3f;
    /// <summary>M6c: at most this many loose bodies move (0: no cap); the smallest under DebrisCapMaxMassKg rest first.</summary>
    public int MaxLooseBodies { get; set; } = 100;
    public float DebrisCapMaxMassKg { get; set; } = 0.1f;
    /// <summary>Dust: a free fragment (handoff cluster) or loose body lighter than this becomes suspended dust of its
    /// material in the gas field instead of a tiny rigid body (kg; 0: off, the old behaviour). See Simulation.Dust.cs.</summary>
    public float DustMaxMassKg { get; set; } = 0.1f;
    /// <summary>Dust: settling speed in still air under 1 g of dust with the density of rock (2700 kg/m3), m/s. Other
    /// dust scales with its solid density (Stokes: speed ~ density), clamped to 0.1x..4x; a material's own
    /// "dustSettleSpeedMs" (soot: 5 mm/s) overrides it. Speeds scale with the local gravity.</summary>
    public float DustSettleSpeedMs { get; set; } = 0.5f;
    /// <summary>Dust: settled dust becomes a loose rubble cell once the bed holds this fraction of a full rubble cell's mass.</summary>
    public float DustBedFillFraction { get; set; } = 1f;
    /// <summary>Dust: vapour of a material that boils above DustCondenseMinBoilK (metals, rock, ceramic) condenses
    /// into dust of that material when its gas cools below the boiling point.</summary>
    public bool DustCondense { get; set; } = true;
    /// <summary>Spark tool (PaintKind.Spark): temperature the spark brings gas and fuel up to, K. Above the ignition
    /// temperature of every reaction in reactions.json.</summary>
    public float SparkTemperatureK { get; set; } = 1400;
    /// <summary>At scene load, the gas touching a liquid surface (a lake, a tank) starts saturated with the liquid's
    /// vapour at the same total pressure and temperature, so nothing evaporates at rest. Off: dry air over water
    /// takes its vapour in the first step, a 2 % pressure kick that sends sound waves through the whole atmosphere
    /// and keeps it awake (planet-city-atmosphere with its lake: 12 -> 440 ms/step).</summary>
    public bool SaturateLiquidSurfacesAtLoad { get; set; } = true;
    public float DustCondenseMinBoilK { get; set; } = 1000;
    /// <summary>M6c: Verlet skin of the contact neighbour list, as a fraction of particle size (0: search every sub-step).
    /// Exact: the list is rebuilt before any particle could reach a pair it does not hold. Off: in a hit the particle set
    /// or the bonds change on nearly every sub-step, so the list was never re-used (M6c measurement).</summary>
    public float ContactSkin { get; set; } = 0;
    public float QuietSpeedMs { get; set; } = 0.02f;
    public float SettleSpeedMs { get; set; } = 0.5f;
    public float SettleFractionOfImpact { get; set; } = 0.01f;
    public float FastBodySpeedMs { get; set; } = 20;
    /// <summary>M6f: a body faster than FastBodySpeedMs that is lifted out of an overlap by position (velocity kept) this
    /// many sub-steps in a row is handed to the event solver (a lift-and-fall-back loop that never ends; battle-100
    /// hit 88). 0 = off (the M6e behaviour).</summary>
    public int JamLiftLimit { get; set; } = 1000;
    public int ClusterCheckEvery { get; set; } = 16;
    /// <summary>Fragment budget (M6b). Unanchored matter at rest is made asleep when its tile joins an event, and
    /// slow fragments go back to sleep: asleep particles are held like structure and are not stepped. Below this
    /// speed (m/s) a fragment is put to sleep (its kinetic energy becomes heat, its momentum goes to the ship frame).</summary>
    public float SleepSpeedMs { get; set; } = 1.0f;
    /// <summary>A piece resting against something (or held by structure) also sleeps below this fraction of its
    /// yield speed against the weakest solid in the event (it cannot do secondary damage).</summary>
    public float HarmlessYieldFraction { get; set; } = 1.0f;
    /// <summary>The same for liquid pieces (a splash, a sloshing tank).</summary>
    public float LiquidHarmlessYieldFraction { get; set; } = 1.0f;
    /// <summary>An impulse that would move an asleep particle by more than this (m/s) wakes it.</summary>
    public float WakeSpeedMs { get; set; } = 0.5f;
    /// <summary>The same for an asleep liquid particle: stored liquid is not stirred awake by a slow push from its
    /// neighbours (well below the speed at which a liquid splash can yield a solid).</summary>
    public float LiquidWakeSpeedMs { get; set; } = 20;
    /// <summary>An asleep piece of at most this area (m^2 of the slice) wakes whole when hit (it keeps its momentum); a
    /// bigger one (a console, a crate) answers like structure: only what the hit loads past yield breaks loose, and the
    /// rest passes the impulse to the ship frame.</summary>
    public float WakeWholeMaxAreaM2 { get; set; } = 0.05f;
    /// <summary>Live particles above which newly activated tiles are refined at most to rung 1 (above twice this: not
    /// at all). 0 = no budget.</summary>
    public int ParticleBudget { get; set; } = 5000; // M6c speed default (was 20000)
    /// <summary>Moving particles from which the bond and contact passes are split into parallel strips. 0 = never.</summary>
    public int StripSolveMinParticles { get; set; } = 1500;
    /// <summary>Vapour slower than this (m/s) is not held as particles: it enters the gas field at once.</summary>
    public float VapourHoldMinSpeedMs { get; set; } = 50;
    /// <summary>An event-owned fragment farther than this (m) from every tile of its event's region leaves the event: its
    /// next hard hit raises a new, local event (keeps each event's frame local). 0 = never.</summary>
    public float EventReachM { get; set; } = 1.0f;
    /// <summary>Liquids take part in sleep (asleep when reached at rest, put to sleep when slow). Off: stored liquid
    /// reached by an event is all moving particles, as before M6b.</summary>
    public bool SleepLiquids { get; set; } = true;
    /// <summary>Off switch for the fragment budget (comparison runs).</summary>
    public bool SleepEnabled { get; set; } = true;
    public float AxialBondAreaFraction { get; set; } = 0.7f;
    public float DiagonalBondAreaFraction { get; set; } = 0.3f;
    public float PositionJitterFraction { get; set; } = 0.04f;
    public float FrameMinIntervalS { get; set; } = 1e-7f;
    public float FrameMaxIntervalS { get; set; } = 0.01f;
    public int MaxFramesPerEvent { get; set; } = 240;
    /// <summary>Overlay memory one event's frames may hold (bytes); big crops get fewer frames.</summary>
    public long FrameBudgetBytes { get; set; } = 16L << 20;
    /// <summary>Dead particles are dropped between outer steps once the set holds at least this many and half are dead.</summary>
    public int CompactMinParticles { get; set; } = 20000;
    public double CompactDeadFraction { get; set; } = 0.5; // float trial: a bookkeeping ratio, left double (tests set it)
    public float AmbientRadiationK { get; set; } = 3;
    public float GasSolidHeatTransferWm2K { get; set; } = 10;
    /// <summary>Liquid against a solid wall (convection / nucleate boiling film), W/m^2 K.</summary>
    public float LiquidWallHtcWm2K { get; set; } = 1000;
    public float GasCfl { get; set; } = 0.4f;
    /// <summary>Local time stepping: a gas tile may step up to 2^GasLtsLevels times longer than the finest one.</summary>
    public int GasLtsLevels { get; set; } = 4;
    public float GasSleepRelTol { get; set; } = 1e-7f;
    /// <summary>A gas tile stays awake while any cell's velocity changes by more than this per sub-step (m/s).</summary>
    public float GasSleepSpeedTol { get; set; } = 1e-8f;
    /// <summary>Ambient-boundary scenes under gravity only: a cell's momentum change per sub-step below this fraction of
    /// its pressure impulse on one face (p A h), and a relative mass / energy change below it, does not keep its tile
    /// awake. The well-balanced gravity terms cancel only to float rounding (about 1e-7 of p A h per face), far above
    /// GasSleepSpeedTol, so stratified air at rest never slept. 0: off (the plain tolerances, as in every other scene).</summary>
    public float GasSleepAmbientTol { get; set; } = 1e-6f;
    /// <summary>Two-stage (SSP-RK2) gas update instead of forward Euler.</summary>
    public bool GasRk2 { get; set; } = false;
    /// <summary>HLLC flux between gas states (else HLLE everywhere).</summary>
    public bool GasHllc { get; set; } = true;
    /// <summary>Low-Mach velocity reconstruction at faces (Thornber et al.).</summary>
    public bool GasLowMach { get; set; } = true;
    public float GasMinDensity { get; set; } = 1e-5f;
    /// <summary>M6d free-molecular exterior (zero G, sink on): gas outside the intact ship thinner than this (kg/m3) at
    /// the start of a gas cycle is not resolved; it streams away (booked as outflow), and the cell is a sink for the
    /// cycle. 0 = off (the M6c behaviour).</summary>
    public float GasFreeMolecularDensity { get; set; } = 1e-2f;
    /// <summary>M6d: gas-gas face fluxes computed with Vector&lt;double&gt; (same results as the scalar path).</summary>
    public bool GasSimd { get; set; } = true;
    /// <summary>M6d: cache GasOpen per cell for the gas step (same results).</summary>
    public bool GasOpenCache { get; set; } = true;
    /// <summary>M6e: run the gas sub-step's parallel loops on persistent worker threads (the caller plus SANDSIM_THREADS - 1,
    /// see GasWorkerPool) instead of Parallel.ForEach, with the primitive and save passes fused (same results; on by
    /// default: 8–40% faster on the gas rows at 6 threads, no change at 1, where no pool is made).
    /// SANDSIM_CFG="GasPool=False" gives the M6d / float-trial gas path back. <see cref="GasPinCpus"/> needs this on.</summary>
    public bool GasPool { get; set; } = true;
    /// <summary>M6e: how long an idle gas worker spins before it blocks (microseconds).</summary>
    public float GasPoolSpinUs { get; set; } = 200;
    /// <summary>
    /// M6e: pin the gas worker threads to logical CPUs. <b>Kept, but off by default</b> (empty string = no pinning).
    /// <para>What it does: each gas thread is tied to one logical CPU, so the OS cannot move it between cores or onto an
    /// efficiency core in the middle of a gas step. It only acts when <see cref="GasPool"/> is on and SANDSIM_THREADS
    /// is more than 1 (one thread uses no pool and is never pinned). Only the gas threads are pinned; particles,
    /// health and node builds still run on the .NET thread pool, unpinned.</para>
    /// <para>The list: comma-separated CPU numbers and ranges, in order, e.g. "0,2,4,6,8,10" or "0-5,12-15". Gas
    /// thread k takes entry k; thread 0 is the simulation's own (calling) thread, pinned for the gas step only and set
    /// back to its old CPU mask afterwards (Linux and Windows, M6h; see <see cref="GasWorkerPool.UnpinCaller"/>);
    /// threads 1 .. SANDSIM_THREADS-1 are the pool's workers, pinned for their life. Entries that are not CPUs of
    /// this machine (negative, or ≥ the logical CPU count) are dropped silently.</para>
    /// <para>Thread count vs list length: fewer threads than entries use only the first entries; more threads than
    /// entries wrap round (thread k takes entry k mod length), so two threads then share one CPU.</para>
    /// <para>On Jon's laptop (i7-13620H, 16 logical CPUs): the performance cores are the hyperthread pairs 0/1, 2/3 …
    /// 10/11, and 12–15 are the efficiency cores. The list that follows the hardware is
    /// "0,2,4,6,8,10,1,3,5,7,9,11,12-15": up to 6 threads get a P-core each, 7–12 add the P-cores' second
    /// hyperthreads, 13–16 add the E-cores, and more than 16 wrap onto CPUs already in use.</para>
    /// <para>Why off: measured at 6 threads with the same binary (NOTES §1 "Gas leftovers", M6e) with the list above
    /// (at 6 threads only its first six entries, 0,2,4,6,8,10, are used), against no pinning: fighter −1%, hyper
    /// 8 km/s −4%, rod +3%, heavy rod +1%, hyper 15 km/s +42% (a noisy row). No gain on this laptop. It may help on a
    /// busier or larger machine. Results are the same to the last bit pinned or not (M6eTests).</para>
    /// <para>To turn it on without rebuilding: <c>SANDSIM_THREADS=6 SANDSIM_CFG="GasPinCpus=0,2,4,6,8,10"</c>
    /// (SANDSIM_CFG splits settings on ';' and name from value on '=', so commas and dashes in the list are fine).
    /// Or set the property in code.</para>
    /// </summary>
    public string GasPinCpus { get; set; } = "";
    /// <summary>
    /// M6e: gathered gas faces instead of the coloured scatter. <b>Kept, but off by default.</b>
    /// <para>What it does: the face pass normally works in 4 colours of tiles (tiles of one colour are two apart) and
    /// each face adds its flux straight into both of its cells; the colours keep two threads from writing one cell, at
    /// the cost of 4 parallel loops per stage. With the gather each face instead writes what it gives each cell into
    /// that cell's side slot (E, S, W, N), so no two faces write the same memory and all due tiles run in one loop;
    /// the apply pass then gathers a cell's four slots, in the scatter's order, before applying them. Code in
    /// Simulation.GasGather.cs.</para>
    /// <para>Results are the same as the scatter to the last bit (tested: M6eTests, zero G at 6 and 1 threads,
    /// SSP-RK2, gravity; and every bench row and battle-20 hit identical).</para>
    /// <para>Why off: it is slower on Jon's laptop (NOTES §5, M6e step 2 table, medians gather off → on): +5% to +9% at
    /// 6 threads and +8% to +16% at 1 thread. The extra write and read of the per-face slots costs more in the apply
    /// pass (4.2 → 12.0 s in a 1-thread profile) than the three colour barriers per stage it removes, which are cheap
    /// with the persistent workers (<see cref="GasPool"/>). It may pay on a machine with many more cores, where
    /// barriers cost more.</para>
    /// <para>To turn it on: SANDSIM_CFG="GasGather=True" (or set it in code). It quietly falls back to the scatter
    /// when the grid does not fit its packing (tile size below 2 or above 63 cells, or more than 64 gas species;
    /// see GatherFits).</para>
    /// </summary>
    public bool GasGather { get; set; } = false;
    /// <summary>Zero G: open cells outside the intact ship farther than this from matter are an exterior sink (0: off).</summary>
    public float GasSinkDistanceM { get; set; } = 0.05f;
    /// <summary>Zero G: gas thinner than this (kg/m^3) is removed after each gas step, booked as outflow (0: off).</summary>
    public float GasFloorDensity { get; set; } = 1e-3f;
    public int ReplaySnapshotsKept { get; set; } = 4;
    /// <summary>M6c: keep replay snapshots also for events the simulation raises itself (debris impacts, structural
    /// failures). Off: a full copy of the simulation per debris impact cost ~10 s in a 20-hit battle.</summary>
    public bool ReplayInternalEvents { get; set; } = false;
    /// <summary>Lumped gas nodes in zero G: calm connected gas volumes are held as one well-mixed state, not stepped.</summary>
    public bool GasLumping { get; set; } = true;
    /// <summary>Gas faster than this fraction of its sound speed is resolved.</summary>
    public float GasLumpMach { get; set; } = 0.15f;
    /// <summary>Relative pressure difference (to a neighbour or to the node's mixed state) that is resolved, and how much
    /// hotter than them a hot spot must be to stay resolved (cells near ignition with both reactants always are).</summary>
    public float GasLumpPressureTol { get; set; } = 0.02f;
    public float GasLumpTempTol { get; set; } = 0.5f;
    /// <summary>Relative difference from the node's mixed pressure that is resolved (node-wide check). Looser than the
    /// neighbour test: sound ringing in a compartment (smooth, a few per cent) is mixed into the node; jumps between
    /// neighbouring cells (shocks, blast fronts, an opening) are still resolved at <see cref="GasLumpPressureTol"/>.</summary>
    public float GasLumpNodePressureTol { get; set; } = 0.25f;
    /// <summary>Species mass-fraction difference that is resolved (layers of different gases are not mixed at once).</summary>
    public float GasLumpMixTol { get; set; } = 0.05f;
    /// <summary>Resolved band around disturbed tiles, in tiles.</summary>
    public int GasLumpBandTiles { get; set; } = 1;
    /// <summary>Slow-layer bodies faster than this keep the gas around them resolved (drag).</summary>
    public float GasLumpBodySpeedMs { get; set; } = 30;
    /// <summary>A node that drained faster than a still volume can is resolved for this long (s).</summary>
    public float GasLumpHoldS { get; set; } = 0.05f;
    /// <summary>Zero G: a tile disturbed only by flow, pressure, temperature or mixing is resolved for at most this long
    /// (then folded into its node), unless it is within GasOpeningTiles of an opening.</summary>
    public float GasResolveHoldS { get; set; } = 0.01f;
    /// <summary>Zero G: a node whose openings imply interior flow faster than this Mach number (opened over much of its
    /// width, e.g. E4's bay roof) is resolved; smaller openings drain the node through the resolved patch at the opening.</summary>
    public float GasOpenSideMach { get; set; } = 0.5f;
    /// <summary>Zero G: how long such an opened volume stays resolved (it vents in tens of ms) before it is folded.</summary>
    public float GasOpenSideHoldS { get; set; } = 0.2f;
    public int GasOpeningTiles { get; set; } = 2;
    /// <summary>Event sub-steps a boiling particle stays a particle after its last hard contact.</summary>
    public int VapourHoldSteps { get; set; } = 8;
    /// <summary>Free molten droplets faster than this stay event particles (a spray) instead of becoming rigid bodies.</summary>
    public float DropletKeepSpeedMs { get; set; } = 1000;
    /// <summary>Liquid particles slower than this do not pull static matter outside the event into it.</summary>
    public float LiquidGrowSpeedMs { get; set; } = 2;
    /// <summary>All-liquid slow-layer bodies slower than this rejoin the static matter they touch (wet it).</summary>
    public float LiquidRejoinSpeedMs { get; set; } = 300;
    /// <summary>Longest laser sub-step (s).</summary>
    public float LaserStepS { get; set; } = 5e-4f;
    /// <summary>Frame interval of laser and blast events while they run (s).</summary>
    public float SourceFrameIntervalS { get; set; } = 2e-3f;
    /// <summary>Detonation energy per kg of products (TNT, 4.6 MJ/kg): sets the gas mass a blast adds.</summary>
    public float BlastProductsJPerKg { get; set; } = 4.6e6f;
    /// <summary>A blast event stays running this long after its deposit (frames, wall checks).</summary>
    public float BlastWatchS { get; set; } = 0.05f;
    /// <summary>Blast wall check: deepest a wall is followed through its thickness (cells). Far above any real wall; a
    /// solid deeper than this (or one that runs out of the grid after more than 6 cells: ground) counts as backed.</summary>
    public int BlastWallMaxCells { get; set; } = 512;
    /// <summary>Liquid blast coupling: fraction of the charge energy (in a tank with gas space to vent into) that is
    /// stored as elastic compression of the liquid, the shock share of an underwater explosion (about half the charge
    /// energy, less what is lost near the charge). A full tank (no gas space) takes all of it. See Simulation.Blast.</summary>
    public float BlastLiquidCoupling { get; set; } = 0.3f;
    /// <summary>Liquid blast pulse decay time = this many acoustic passes over the liquid region (size / sound speed).</summary>
    public float BlastLiquidDecayPasses { get; set; } = 3;
    /// <summary>Largest liquid region (cells) a blast couples into; bigger bodies of liquid are cut off at this size.</summary>
    public int BlastLiquidMaxCells { get; set; } = 400000;
    /// <summary>Contact charge: fraction of the charge energy that enters the touched plate as a stress wave (10-30% for
    /// a contact charge on metal); the rest stays with the products (the ordinary gas deposit).</summary>
    public float ContactCouplingFraction { get; set; } = 0.2f;
    /// <summary>Contact charge: dynamic spall strength / static tensile strength (steel spalls at about 1-2 GPa against
    /// a static 0.4-0.5 GPa).</summary>
    public float SpallStrengthFactor { get; set; } = 3;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
    };

    public static SimConfig Parse(string json) => JsonSerializer.Deserialize<SimConfig>(json, Json) ?? new SimConfig();
}

/// <summary>Health formula weights from Data/health.json (brief D3).</summary>
public sealed class HealthConfig
{
    public float MassExponent { get; set; } = 1;
    public float BondExponent { get; set; } = 1;
    public float ContentsExponent { get; set; } = 1;
    public float HeatWeight { get; set; } = 0.5f;
    public float DamageWeight { get; set; } = 0.5f;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
    };

    public static HealthConfig Parse(string json) => JsonSerializer.Deserialize<HealthConfig>(json, Json) ?? new HealthConfig();
}

/// <summary>
/// Where the data files come from. Default: the Data folder next to SandSim.Core.dll (copied at build), else the
/// embedded copy. SANDSIM_DATA_DIR overrides the folder; a harness can also be built with explicit paths.
/// </summary>
public sealed class SimData
{
    public required MaterialTable Materials { get; init; }
    public required SimConfig Config { get; init; }
    public required HealthConfig Health { get; init; }
    public string ReactionsJson { get; init; } = "{\"reactions\":[]}";

    public static SimData LoadDefault(string? materialsPath = null, string? dataDir = null)
    {
        dataDir ??= Environment.GetEnvironmentVariable("SANDSIM_DATA_DIR");
        if (string.IsNullOrEmpty(dataDir))
        {
            string here = Path.Combine(Path.GetDirectoryName(typeof(SimData).Assembly.Location) ?? ".", "Data");
            if (File.Exists(Path.Combine(here, "materials.json"))) dataDir = here;
        }
        string Read(string file)
        {
            if (!string.IsNullOrEmpty(dataDir))
            {
                string p = Path.Combine(dataDir, file);
                if (File.Exists(p)) return File.ReadAllText(p);
            }
            return ReadEmbedded(file);
        }
        string matJson = materialsPath != null ? File.ReadAllText(materialsPath) : Read("materials.json");
        var mats = MaterialTable.Parse(matJson);
        return new SimData
        {
            Materials = mats,
            Config = SimConfig.Parse(Read("sim.json")),
            Health = HealthConfig.Parse(Read("health.json")),
            ReactionsJson = TryRead(Read, "reactions.json") ?? "{\"reactions\":[]}",
        };
    }

    private static string? TryRead(Func<string, string> read, string file)
    {
        try { return read(file); } catch (FileNotFoundException) { return null; }
    }

    private static string ReadEmbedded(string file)
    {
        var asm = Assembly.GetExecutingAssembly();
        using var s = asm.GetManifestResourceStream("SandSim.Core.Data." + file) ?? throw new FileNotFoundException("embedded data file missing", file);
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }
}
