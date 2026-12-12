/*
 * sandsim_c: C core of the SandSim v2 solver (claude-v2-c).
 *
 * Stable C ABI. Every entry point takes plain pointers to the caller's arrays (the C# side pins its arrays for the
 * call; the arrays are never kept after a call returns) and plain-value parameter structs. No global mutable state:
 * two simulations may call in from two threads at once. All structs are #pragma pack-free, naturally aligned, and
 * mirrored field for field in src/SandSim.Core/Native/CNative.cs; bump SS_ABI_VERSION when one changes.
 *
 * Arithmetic: compiled with -O3 -march=native but WITHOUT -ffast-math and with -ffp-contract=off, and every
 * expression is written in the C# evaluation order, so a kernel gives the same floats as the C# code it replaces
 * (tests compare them bit for bit; see README "Determinism").
 */
#ifndef SANDSIM_C_H
#define SANDSIM_C_H

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#define SS_ABI_VERSION 14

#if defined(_WIN32)
#define SS_API __declspec(dllexport)
#else
#define SS_API __attribute__((visibility("default")))
#endif

/* Cell kinds and flags (World.cs). */
enum { SS_EMPTY = 0, SS_SOLID = 1, SS_GRANULAR = 2, SS_LIQUID = 3 };
enum { SS_AMB_VACUUM = 0, SS_AMB_GAS = 1, SS_AMB_WALL = 2 };

/* Per-material numbers the kernels need, one array per field, indexed by material id (MaterialTable). The derived
 * energies are computed by the C# property getters and passed in, so they are the same floats. */
typedef struct ss_mats {
    int32_t count;
    const float *cp_solid, *cp_liquid, *cv_gas, *melt_k, *boil_k, *latent_fusion;
    const float *e_melt_start, *e_melt_end, *e_boil_start, *e_boil_end;
    const float *conductivity, *liquid_conductivity, *granular_packing, *emissivity;
} ss_mats;

/* Gas field (GasField.cs): per-species mass per cell, totals, momentum, energy. */
typedef struct ss_gas {
    int32_t ns;                 /* species slots in use */
    float *const *rho;          /* [ns][n] */
    float *total, *mx, *my, *en;
    const float *sp_cv, *sp_r, *sp_h0; /* per species slot */
} ss_gas;

/* Base grid (World.cs). */
typedef struct ss_world {
    int32_t w, h, n, tile_size, tiles_x, tiles_y;
    float cell, depth, cell_volume;
    const int16_t *mat;
    uint8_t *kind;
    float *mass, *energy, *peak_t;
    const int32_t *body_at;
    const int32_t *tile_owner;  /* per tile */
    const int32_t *tile_idx;    /* per cell */
} ss_world;

/* Gas tile sleep state the kernels may wake (Simulation.GasFlow.cs GasWakeCell). */
typedef struct ss_gas_tiles {
    uint8_t *active;            /* bool per tile */
    int32_t *quiet;             /* per tile */
} ss_gas_tiles;

/* ------------------------------------------------------------------------------------------------ thermal */

typedef struct ss_thermal_params {
    float dt;                       /* thermal interval (s) */
    float gas_solid_htc_area;       /* GasSolidHeatTransferWm2K * cell * depth */
    float liquid_wall_htc;          /* LiquidWallHtcWm2K */
    float ambient_radiation_k;
    float wake_floor;               /* GasSleepAmbientTol in ambient scenes under gravity, else 0 */
    int32_t threads;                /* 0 or 1: serial */
} ss_thermal_params;

typedef struct ss_thermal_out {
    double lost_energy;             /* in/out of ss_thermal_run: the LostEnergy ledger, radiation added */
    int32_t condensed;              /* condensed free cells at the start */
    int32_t any_gas;                /* some cell holds gas */
    int32_t sub;                    /* conduction sub-steps taken */
    int32_t n_candidates;           /* cells written to candidates (ascending) */
} ss_thermal_out;

/* Scratch owned by the caller, sized for the grid (n cells); kept between calls (the C# _tmpT role). */
typedef struct ss_thermal_scratch {
    float *t, *de, *k, *c, *qe, *qs; /* n floats each */
    uint8_t *flag;                   /* n bytes */
    int32_t *candidates;             /* n ints */
} ss_thermal_scratch;

/*
 * One thermal interval (Simulation.Thermal.cs ThermalSubstep) in two calls:
 *  ss_thermal_prepare: which cells are condensed and free, their temperatures, conductivities and capacities; counts
 *                      condensed cells and whether any gas exists (the caller returns early when both are zero, and
 *                      refreshes its sees-space cache otherwise, as ThermalSubstep does).
 *  ss_thermal_run:     conduction, gas-solid exchange and radiation, sub-cycled; then the list of cells PhaseChanges
 *                      must visit (ascending): every condensed cell that can melt, freeze, boil, or exchange vapour
 *                      with an open free neighbour (materials that cannot evaporate or condense now are left
 *                      out: see thermal.c). species_index: material id -> gas species slot, -1 if none. sees_space: per cell, bit f = face f (E,S,W,N) sees open space;
 *                      amb_kind: 2(W+H) ghost kinds (AmbIndex order) or NULL without the ambient boundary.
 * Return 0, or -1 on bad arguments.
 */
SS_API int ss_thermal_prepare(const ss_world *w, const ss_mats *m, const ss_gas *g, const ss_thermal_params *p,
                              ss_thermal_scratch *s, ss_thermal_out *out);
SS_API int ss_thermal_run(const ss_world *w, const ss_mats *m, ss_gas *g, ss_gas_tiles *tiles,
                          const uint8_t *sees_space, const uint8_t *amb_kind,
                          const float *latent_vapour, const float *molar_mass, const int32_t *species_index,
                          const ss_thermal_params *p, ss_thermal_scratch *s, ss_thermal_out *out);

/* ------------------------------------------------------------------------------------------------ loose matter */

enum { SS_GRAV_NONE = 0, SS_GRAV_UNIFORM = 1, SS_GRAV_POINT = 2 };

typedef struct ss_gravity {
    int32_t kind;
    float gx, gy, gcx, gcy, gmag;
} ss_gravity;

/* The rest of the base grid a cell move copies (World.cs). */
typedef struct ss_world_ext {
    int16_t *mat_w;             /* same array as ss_world.mat, writable */
    int16_t *comp;
    float *damage, *bond_scale, *vx, *vy;
    uint8_t *flags, *bonds;
    float ox, oy;               /* grid origin (World.OX, OY) */
} ss_world_ext;

typedef struct ss_loose_scratch {
    float *travel;              /* n, persistent (Simulation._travel) */
    int32_t *moved_stamp;       /* n, persistent (Simulation._movedStamp) */
    float *keys;                /* n */
    int32_t *arr;               /* n */
    int32_t *prev, *sorted;     /* n each: last step's scan and its sorted order (exact cache) */
    int32_t prev_cnt;           /* in/out: entries in prev, -1 = no cache */
    ss_gravity prev_grav;       /* in/out: the gravity the cache was sorted under */
} ss_loose_scratch;

typedef struct ss_loose_io {
    double anchor_px, anchor_py, inj_l; /* in/out ledgers */
    int32_t moved_gen;                  /* in/out (Simulation._movedGen) */
    int32_t moves, listed, sort_cached; /* out */
} ss_loose_io;

/* Simulation.StepLoose (with gravity; the caller returns 0 without). Returns 0, or -1 on bad arguments. */
SS_API int ss_loose_step(const ss_world *w, const ss_world_ext *x, ss_gas *g, ss_gas_tiles *tiles, const ss_gravity *gr,
                         float dt, int32_t threads, ss_loose_scratch *s, ss_loose_io *io);

/* Array.Sort(float[] keys, int[] items) exactly as .NET orders them (introsort; exposed for tests). */
SS_API void ss_dotnet_sort(float *keys, int32_t *items, int32_t n);

/* ------------------------------------------------------------------------------------------------ gas faces */

/* Simulation.GasPrimRec (primitive variables of a cell for the current sub-step). */
typedef struct ss_gas_prim { float rho, u, v, p, c, h, t, t0, phi, s; int32_t stamp; } ss_gas_prim;
/* Simulation.AmbGhost (one grid-edge face of an ambient scene). */
typedef struct ss_amb_ghost { uint8_t kind; float rho, p, e, c, h, rho_c, p_c, t, s; } ss_amb_ghost;

typedef struct ss_gas_face_ctx {
    int32_t w, h, tile_size, tiles_x, tiles_y;
    float cell, depth, cell_volume, ox, oy;
    const uint8_t *open;            /* GasOpen cache (Simulation._openC) */
    const uint8_t *sink;            /* Simulation._gasSink or NULL (no sink) */
    const int32_t *thin_stamp;      /* Simulation._thinStamp or NULL */
    int32_t thin_gen;
    const uint8_t *active;          /* gas tile active flags */
    const int32_t *tile_level;      /* LTS level per tile */
    const int32_t *tile_idx;        /* tile of each cell */
    const int32_t *body_at;
    int32_t lts_cycle;
    const ss_gas_prim *gp;
    const ss_gas *gas;              /* rho, total, en read */
    float *d_mx, *d_my, *d_en;
    float *const *d_rho;
    int32_t *d_stamp;
    int32_t d_gen;
    uint8_t *inflow;
    const ss_amb_ghost *amb;        /* NULL without the ambient boundary */
    const float *amb_y;
    int32_t amb_ns, amb_on;
    ss_gravity grav;
    int32_t has_gravity;
    float gas_min_density;
    int32_t low_mach, hllc;
} ss_gas_face_ctx;

/* FaceTile for each listed tile (all of one colour: no two write the same cell). acc: 8 doubles per listed tile, in
 * and out (InjMass, InjEnergy, InjPx, InjPy, InjL, AnchorPx, AnchorPy, AnchorL). skipped[q] = 1 for a tile left to
 * the caller (a body within one cell of it). h: the finest sub-step; a tile steps h * 2^(lts_cycle - level). */
SS_API int ss_gas_faces(const ss_gas_face_ctx *c, const int32_t *tiles, int32_t ntiles, float h, double *acc,
                        uint8_t *skipped, int32_t threads);

/* ------------------------------------------------------------------------------------------------ gas cell passes */

typedef struct ss_gas_cells_ctx {
    int32_t w, h, tile_size, tiles_x, tiles_y;
    float cell, depth, cell_volume, ox, oy;
    const uint8_t *open;            /* GasOpen cache */
    const uint8_t *sink;            /* or NULL */
    const int32_t *thin_stamp;      /* or NULL */
    int32_t thin_gen;
    const uint8_t *active;          /* gas tile active flags */
    const uint8_t *tile_core;       /* Simulation._tileCore or NULL */
    const int32_t *tile_level;
    int32_t lts_cycle, lts_k;
    ss_gas_prim *gp;
    int32_t prim_gen;
    ss_gas *gas;
    uint8_t *inflow;
    float *u0_mx, *u0_my, *u0_en, *u0_tot;
    float *d_mx, *d_my, *d_en;
    float *const *d_rho;
    const int32_t *d_stamp;
    int32_t *d_done;
    int32_t d_gen;
    int32_t *any_stamp;
    int32_t any_gen;
    const int32_t *g_node;          /* or NULL (no nodes) */
    const ss_amb_ghost *amb;        /* NULL without the ambient boundary */
    ss_gravity grav;
    int32_t has_gravity;
    float gas_min_density, sleep_rel_tol, sleep_ambient_tol, sleep_speed_tol;
} ss_gas_cells_ctx;

typedef struct ss_gas_clip { int32_t tile_pos, cell, species; float deficit; } ss_gas_clip;

/* BuildOpenCache: open[c] = GasOpenRaw(c). p_occ: Simulation._pOcc (event particles), may be NULL. */
SS_API int ss_gas_open_cache(const ss_world *w, const int32_t *p_occ, int32_t p_occ_len, int32_t p_occ_gen, uint8_t *open,
                             int32_t threads);
/* PrepareSubstep's tile loop (single stage): primitives, inflow reset, start state (save), tile_smax[t] (all). */
SS_API int ss_gas_prep(const ss_gas_cells_ctx *c, const int32_t *tiles, int32_t ntiles, int32_t all, int32_t save,
                       float *tile_smax, int32_t threads);
/* Clips (over-drained cells set to zero) of ss_gas_apply, in the C# order (tile position, cell, species). The
 * buffer is owned by the caller's handle: zero it once, free it with ss_gas_clip_buf_free. */
typedef struct ss_gas_clip_buf { ss_gas_clip *p; int32_t n, cap; } ss_gas_clip_buf;
SS_API void ss_gas_clip_buf_free(ss_gas_clip_buf *b);
/* The Euler update of GasSubstep (single stage, scatter). */
SS_API int ss_gas_apply(const ss_gas_cells_ctx *c, const int32_t *tiles, int32_t ntiles, ss_gas_clip_buf *clips,
                        int32_t threads);
/* The finish loop: acc 3 doubles per listed tile in/out (AnchorPx, AnchorPy, Lost); updates[q]; changed[q]. */
SS_API int ss_gas_finish(const ss_gas_cells_ctx *c, const int32_t *tiles, int32_t ntiles, float h, double *acc,
                         int32_t *updates, uint8_t *changed, int32_t threads);

/* ------------------------------------------------------------------------------------------------ contacts */

enum { SS_PF_PINNED = 1, SS_PF_DEAD = 128 };
#define SS_MAX_BONDS_PER_PARTICLE 16

/* Event-solver particles and the contact hash of Simulation.FindContactsCore (built by the C# side). */
typedef struct ss_pctx {
    const float *x, *y, *vx, *vy, *s;
    const uint8_t *flags;           /* PFlags */
    const int32_t *bond_slots;      /* SS_MAX_BONDS_PER_PARTICLE per particle, -1 empty */
    const uint8_t *b_alive;
    const int32_t *b_a, *b_b;
    const int32_t *hash_head, *hash_next;
    const int64_t *pcx, *pcy;
    const int8_t *pclass;
    const float *class_h, *class_v;
    const int32_t *class_count;
    int32_t mask, nclasses;
    float cf, skin, h;
} ss_pctx;

/* SearchPairs for dyn[0..n): pairs (oi, oj) in the C# order; returns the pair count (when above cap only the first
 * cap are written: call again with room). */
SS_API int ss_search_pairs(const ss_pctx *c, const int32_t *dyn, int32_t n, int32_t *oi, int32_t *oj, int32_t cap);
/* FilterVerlet over listed pairs [a, b): same return convention. */
SS_API int ss_filter_verlet(const ss_pctx *c, const int32_t *vi, const int32_t *vj, int32_t a, int32_t b, int32_t *oi,
                            int32_t *oj, int32_t cap);

/* FindContactsCore in C (ABI 10): the candidate selection and size classes of the C# code, then, instead of the C#
 * hash, a grid sorted by (class, row, column) with each cell's members in descending index (the order of the C#
 * hash chains). A search visits only occupied cells of the C# window, in the C# order, so the pairs and their order
 * are those of SearchPairs. The grid is an opaque handle (ss_cgrid_new / ss_cgrid_free) that keeps its buffers. */
typedef struct ss_cgrid_in {
    const float *x, *y, *vx, *vy, *s;
    const uint8_t *flags, *nbond, *nbond0;
    const int32_t *bond_slots;
    const uint8_t *b_alive;
    const int32_t *b_a, *b_b;
    int32_t count;                  /* P.Count */
    float cell, cf, skin, h;
} ss_cgrid_in;
typedef struct ss_cgrid ss_cgrid;
SS_API ss_cgrid *ss_cgrid_new(void);
SS_API void ss_cgrid_free(ss_cgrid *g);
/* Build over the dynamic list; returns the candidate count (0: no search needed), -1 on error, -2 when a class spans
 * more than 2^27 cells (the caller then takes the hash path). in must stay valid through the searches. */
SS_API int ss_cgrid_build(ss_cgrid *g, const ss_cgrid_in *in, const int32_t *dyn, int32_t nd);
/* SearchPairs for dyn[0..n) on the built grid: same return convention as ss_search_pairs. */
/* Diagnostics: class windows, rows, cells, member tests, distance passes, particles searched (process totals). */
SS_API void ss_cgrid_stats(int64_t *out);
SS_API int ss_cgrid_search(const ss_cgrid *g, const int32_t *dyn, int32_t n, int32_t *oi, int32_t *oj, int32_t cap);

/* ------------------------------------------------------------------------------------------------ event solver */

enum { SS_PF_LIQUID = 2, SS_PF_FROM_ANCHORED = 8, SS_PF_VAPOUR = 32, SS_PF_ASLEEP = 64 };

/* TryRelease in C#: called by the C solve when a pinned end is asleep or its hold (HoldCapacity, computed in C) is
 * exceeded; it runs the C# TryRelease (wake, release, newly-free lists) on the calling thread. Returns 1 if released. */
typedef int32_t (*ss_release_fn)(int32_t i, float jx, float jy);

/* Event-solver state (Simulation.Particles.cs): particle and bond arrays, materials, the region for HoldCapacity. */
typedef struct ss_esolve {
    float *x, *y, *vx, *vy, *m, *e, *absx, *absy;
    const float *s, *bond_scale;
    uint8_t *flags;
    const int16_t *mat;
    int32_t *last_contact;
    const int32_t *origin, *bond_slots;
    int32_t count;                          /* P.Count */
    const int32_t *b_a, *b_b;
    const uint8_t *b_alive;
    const float *b_lorig, *b_area, *b_weib;
    float *b_cap_t, *b_cap_c, *b_acc;
    uint8_t *b_yielded;
    const int32_t *pair_i, *pair_j;
    int32_t *held_touch;
    int32_t held_len, pstep;
    const ss_mats *mats;                    /* temperature from energy */
    const float *yield_pa, *tensile_pa, *compressive_pa, *failure_strain, *restitution, *friction, *soften_k;
    const float *pair_yield_v;              /* nmat x nmat (Simulation.PairYieldVelocity) */
    int32_t nmat;
    int32_t w, hgt, tile_size, tiles_x;
    float ox, oy, cell, depth, diag_frac, axial_frac;
    const uint8_t *region_bonds;            /* per cell */
    const int32_t *tile_owner;
    const uint8_t *pin_snap;                /* strips: pinned flags at the partition */
    float cf, settle_speed, h;
    float wake_speed, liquid_wake_speed;    /* TryRelease's test for asleep ends */
    ss_release_fn release;
} ss_esolve;

/* Ledger of ApplyPair on pinned ends: the anchor (double, serial) or a strip's (float). */
typedef struct ss_eledger { double px, py, l; float fpx, fpy, fl; int32_t strip; } ss_eledger;

/* SolveBond over bonds[0..nb) then SolveContact over the pairs pairs[0..np) (indices into pair_i/pair_j; NULL: 0..np).
 * strip != 0: in a parallel strip (pin snapshot, float ledger). */
/* Diagnostics: bonds, contacts, TryRelease, HoldCapacity, callbacks, cpu ns, wall ns (process totals). */
SS_API void ss_solve_stats(int64_t *out);
SS_API int ss_solve_pass(const ss_esolve *c, const int32_t *bonds, int32_t nb, const int32_t *pairs, int32_t np,
                         int32_t first_iter, ss_eledger *led);
/* PrepareBond for bonds[0..nb), in parallel when threads > 1 (each bond writes only its own slots). */
SS_API int ss_prepare_bonds(const ss_esolve *c, const int32_t *bonds, int32_t nb, int32_t threads);
/* PartitionConstraints: strips over the dynamic particles (StripOf, edges at the quantiles), the pin snapshot
 * (count bytes), and the bonds and pairs by strip, in their order: bond_out[bond_off[s]..bond_off[s+1]) for strips
 * s = 0..7, then the edge bonds up to bond_off[9]; the same for the pair indices. Returns 1 when strips are on, 0
 * when not (then nothing else is written). edges: 9 floats. */
SS_API int ss_partition(const ss_esolve *c, const int32_t *dyn, int32_t nd, const int32_t *bonds, int32_t nb, int32_t np,
                        int32_t min_particles, float *edges, int32_t *along_x, uint8_t *pin_snap, int32_t *bond_out,
                        int32_t *bond_off, int32_t *pair_out, int32_t *pair_off);
/* The dynamic list (alive, not pinned, in index order) and CollectActiveBonds (stamps: generation gen; Acc = 0 for
 * each listed bond). Returns 0; counts in *nd, *nb. */
SS_API int ss_collect_dyn(const ss_esolve *c, int32_t *dyn, int32_t *nd, int32_t *bonds, int32_t *nb, int32_t *stamp,
                          int32_t gen);
/* PostSubstep's particle loop, scanned in order from dyn[start]: the steps without side effects outside the particle
 * (PeakT, Vapour/Liquid clears of PhaseChange, GrowRegionNear with nothing to pull in) are done here; returns the
 * position of the first particle that needs the C# body (leaves the grid, boils, melts, pulls a tile in), or nd.
 * The C# body is idempotent over what was done here for that particle. */
SS_API int ss_post_scan(const ss_esolve *c, float *peak_t, const int32_t *ev, const uint8_t *kind, const int32_t *body_at,
                        const int32_t *dyn, int32_t start, int32_t nd, float x0, float y0, float x1, float y1,
                        float liquid_grow_speed);
/* PostSubstep's bond test: the failing bonds of bonds[0..nb), in order, into out; returns the count. */
SS_API int ss_bond_failures(const ss_esolve *c, const int32_t *bonds, int32_t nb, int32_t *out);

/* ------------------------------------------------------------------------------------------------ health */

/* Simulation.CompAgg arrays (one chunk's sums), nc components. */
typedef struct ss_hagg {
    float *mass, *half_bonds, *contents, *max_t, *sum_mt, *solid_m, *heat_m, *dmg_m, *cells_f;
    int32_t *cells, *base_cells, *exposed;
} ss_hagg;
/* GridAgg over cells [i0, i1): comp, bonds, damage per cell; gas_total and home_comp of the gas field; soften_k per
 * material (HeatFraction). Same operations and order as the C# loop. */
/* max(0, v[0..n)) (MaxCompId's grid pass) */
SS_API int ss_max_i16(const int16_t *v, int32_t n);
SS_API int ss_health_grid(const ss_world *w, const ss_mats *m, const int16_t *comp, const uint8_t *bonds, const float *damage,
                          const float *gas_total, const int16_t *home_comp, const float *soften_k, int32_t nc, int32_t i0,
                          int32_t i1, ss_hagg *a);

/* ------------------------------------------------------------------------------------------------ dust (ABI 14) */

/* One settling sub-step of one particulate species slot over a list of n cells (Simulation.Dust.cs, DustSettleCs).
 * Per entry: the cell, its x and y targets (-1 none), mode (bits 0-1 x target, bits 2-3 y target: 1 open gas = move,
 * 2 condensed matter = deposit), move fractions fx, fy, potential drops phx, phy (phi_cell - phi_target), unit
 * gravity gux, guy and settle speed w (the deposit needs the gas not to blow up faster). dm, dpx, dpy, de: per-cell
 * scratch (zero on entry, zero on return). dep_*: per entry, deposited mass, energy and momentum (added to). wake: per
 * entry, set to 1 when the moved mass exceeds wake_rel of the cell's gas. */
typedef struct ss_dust_args {
    int32_t slot, n;
    const int32_t *cell, *tx, *ty;
    const uint8_t *mode;
    const float *fx, *fy, *phx, *phy, *gux, *guy, *w;
    float *dm, *dpx, *dpy, *de;
    float *dep_m, *dep_e, *dep_px, *dep_py;
    uint8_t *wake;
    float wake_rel;
} ss_dust_args;
SS_API int ss_dust_settle(const ss_gas *g, const ss_dust_args *a);

/* ------------------------------------------------------------------------------------------------ misc */

SS_API int ss_abi_version(void);
/* Short build description (compiler, flags, OpenMP), static string. */
SS_API const char *ss_build_info(void);
/* Threads OpenMP would use (1 without OpenMP). */
SS_API int ss_max_threads(void);

#ifdef __cplusplus
}
#endif
#endif
