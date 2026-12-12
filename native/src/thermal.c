/*
 * Slow-layer heat (Simulation.Thermal.cs ThermalSubstep without PhaseChanges), data-parallel and exact.
 *
 * The C# loop walks the condensed cells in index order; each cell adds its east and south conduction pairs to both
 * ends and then its four faces (gas exchange, radiation) to itself and the gas cell. A cell's energy change is
 * therefore, in this order: + pair from its north neighbour, + pair from its west neighbour, - its own east pair,
 * - its own south pair, then its face terms. Here:
 *   A (parallel) every east and south pair flux q, from start-of-iteration temperatures (as in C#);
 *   B (parallel) each cell gathers qN + qW - qE - qS in that order (same floats as the scatter);
 *   C (serial, surface cells only, index order) the face terms, which read and write gas cells in sequence;
 *   D (parallel) energy, temperature, peak temperature and capacity updates.
 * Every expression keeps the C# operand order and the library is built without contraction or fast-math, so the
 * results equal the C# path bit for bit (tests: ThermalCTests).
 */
#include <stdlib.h>
#include <string.h>
#include "common.h"

#define SIGMA 5.670374419e-8f
#define MAX_GAS_DT_PER_EXCHANGE 2.0f
#define F_COND 1u
#define F_SURF 2u

static inline float conductivity_of(const ss_world *w, const ss_mats *m, int i)
{
    int id = w->mat[i];
    switch (w->kind[i]) {
    case SS_LIQUID: return m->liquid_conductivity[id];
    case SS_GRANULAR: return m->conductivity[id] * m->granular_packing[id] * 0.5f;
    default: return m->conductivity[id];
    }
}

static inline float cell_t(const ss_world *w, const ss_mats *m, int i)
{
    return w->mass[i] > 0 ? mat_temperature_from_e(m, w->mat[i], w->energy[i] / w->mass[i]) : 0;
}

static inline float capacity_of(const ss_world *w, const ss_mats *m, int i)
{
    return w->mass[i] * mat_heat_capacity(m, w->mat[i], w->energy[i] / w->mass[i]);
}

int ss_thermal_prepare(const ss_world *w, const ss_mats *m, const ss_gas *g, const ss_thermal_params *p,
                       ss_thermal_scratch *s, ss_thermal_out *out)
{
    if (!w || !m || !g || !p || !s || !out) return -1;
    const int n = w->n, W = w->w, H = w->h;
    float dt_stable = INFINITY;
    int condensed = 0, any_gas = 0;
    const float depth = w->depth;
    int nt = cs_threads(p->threads);
    (void)H;
#pragma omp parallel for num_threads(nt) schedule(static) reduction(+:condensed) reduction(|:any_gas) reduction(min:dt_stable)
    for (int i = 0; i < n; i++) {
        if (g->total[i] > 0) any_gas = 1;
        uint8_t f = 0;
        if (w->mass[i] > 0 && tile_free(w, i)) {
            f = F_COND;
            condensed++;
            s->t[i] = cell_t(w, m, i);
            float k = conductivity_of(w, m, i);
            float cap = capacity_of(w, m, i);
            s->k[i] = k;
            s->c[i] = cap;
            float k4 = k * depth * 4;
            if (k4 > 0) {
                float v = 0.4f * cap / k4;
                /* Math.Min over the cells: order-free (no NaN from positive inputs) */
                if (v < dt_stable) dt_stable = v;
            }
            int x = i % W, y = i / W;
            /* a face to a cell that is neither condensed nor a body, or out of the grid: visited in pass C */
            if (x == W - 1 || x == 0 || y == 0 || y == w->h - 1) f |= F_SURF;
            else {
                int js[4] = { i + 1, i + W, i - 1, i - W };
                for (int q = 0; q < 4; q++) {
                    int j = js[q];
                    if (!(w->mass[j] > 0 || w->body_at[j] != 0)) { f |= F_SURF; break; }
                }
            }
        }
        s->flag[i] = f;
    }
    out->condensed = condensed;
    out->any_gas = any_gas;
    float dt = p->dt;
    int sub = (int)ceilf(dt / dt_stable);
    if (sub < 1) sub = 1;
    if (sub > 64) sub = 64;
    out->sub = sub;
    out->n_candidates = 0;
    return 0;
}

/* Conduction pair i -> j (j east or south of i), both condensed and free; C# operand order. */
static inline float pair_q(const ss_world *w, const ss_thermal_scratch *s, int i, int j, float h, float area,
                           float liquid_wall_htc)
{
    float ki = s->k[i], kj = s->k[j];
    if (ki <= 0 || kj <= 0) return 0;
    float g = 2 * ki * kj / (ki + kj) * w->depth;
    int li = w->kind[i] == SS_LIQUID, lj = w->kind[j] == SS_LIQUID;
    if (li != lj && (li ? w->kind[j] : w->kind[i]) == SS_SOLID) {
        float kw = li ? kj : ki;
        float g_film = liquid_wall_htc * area, g_wall = 2 * kw * w->depth;
        g = cs_maxf(g, 1 / (1 / g_film + 1 / g_wall));
    }
    float ti = s->t[i], tj = s->t[j];
    float q = g * (ti - tj) * h;
    float ci = s->c[i], cj = s->c[j];
    float q_max = fabsf(ti - tj) * ci * cj / (ci + cj);
    if (fabsf(q) > q_max) q = q > 0 ? q_max : -q_max;
    return q;
}

static inline int amb_kind_at(const ss_world *w, const uint8_t *amb, int x, int y, int dx, int dy)
{
    if (!amb) return SS_AMB_VACUUM;
    int k = dx < 0 ? y : dx > 0 ? w->h + y : dy < 0 ? 2 * w->h + x : 2 * w->h + w->w + x;
    return amb[k];
}

/* Simulation.Psat (Clausius-Clapeyron through the normal boiling point); expf is glibc's, as MathF.Exp on Linux. */
static inline float psat(const ss_mats *m, const float *latent_vapour, const float *molar_mass, int id, float t)
{
    if (t <= 0 || latent_vapour[id] <= 0) return 0;
    float a = latent_vapour[id] * molar_mass[id] / 8.314462618f;
    float x = -a * (1 / t - 1 / m->boil_k[id]);
    if (x > 50) x = 50;
    return 101325 * expf(x);
}

int ss_thermal_run(const ss_world *w, const ss_mats *m, ss_gas *g, ss_gas_tiles *tiles,
                   const uint8_t *sees_space, const uint8_t *amb_kind,
                   const float *latent_vapour, const float *molar_mass, const int32_t *species_index,
                   const ss_thermal_params *p, ss_thermal_scratch *s, ss_thermal_out *out)
{
    if (!w || !m || !g || !tiles || !sees_space || !p || !s || !out) return -1;
    const int n = w->n, W = w->w, H = w->h;
    const int sub = out->sub > 0 ? out->sub : 1;
    const float h = p->dt / sub;
    const float area = w->cell * w->depth;
    const float h_gas = p->gas_solid_htc_area;
    const float wake_floor = p->wake_floor;
    const float ta = p->ambient_radiation_k;
    const float lw = p->liquid_wall_htc;
    int nt = cs_threads(p->threads);
    /* in/out: the caller's LostEnergy ledger, added to face by face as the C# loop does (same double rounding) */
    double lost = out->lost_energy;
    static const int DXs[4] = { 1, 0, -1, 0 }, DYs[4] = { 0, 1, 0, -1 };

    for (int it = 0; it < sub; it++) {
        /* A: pair fluxes */
#pragma omp parallel for num_threads(nt) schedule(static)
        for (int i = 0; i < n; i++) {
            if (!(s->flag[i] & F_COND)) continue;
            int x = i % W, y = i / W;
            float qe = 0, qs = 0;
            if (x + 1 < W && (s->flag[i + 1] & F_COND)) qe = pair_q(w, s, i, i + 1, h, area, lw);
            if (y + 1 < H && (s->flag[i + W] & F_COND)) qs = pair_q(w, s, i, i + W, h, area, lw);
            s->qe[i] = qe;
            s->qs[i] = qs;
        }
        /* B: gather in the scatter's order */
#pragma omp parallel for num_threads(nt) schedule(static)
        for (int i = 0; i < n; i++) {
            if (!(s->flag[i] & F_COND)) continue;
            int x = i % W, y = i / W;
            float de = 0;
            if (y > 0 && (s->flag[i - W] & F_COND)) de += s->qs[i - W];
            if (x > 0 && (s->flag[i - 1] & F_COND)) de += s->qe[i - 1];
            de -= s->qe[i];
            de -= s->qs[i];
            s->de[i] = de;
        }
        /* C: faces of surface cells, serial in index order. F_SURF is only set with F_COND: eight flags at a time
         * without F_SURF are skipped (same cells, same order). */
        for (int i = 0; i < n; i++) {
            if ((i & 7) == 0 && i + 8 <= n) {
                uint64_t v;
                memcpy(&v, s->flag + i, sizeof v);
                if ((v & (0x0101010101010101ull * F_SURF)) == 0) { i += 7; continue; }
            }
            if ((s->flag[i] & (F_COND | F_SURF)) != (F_COND | F_SURF)) continue;
            int x = i % W, y = i / W;
            for (int f = 0; f < 4; f++) {
                int nx = x + DXs[f], ny = y + DYs[f];
                int in = (unsigned)nx < (unsigned)W && (unsigned)ny < (unsigned)H;
                int j = in ? ny * W + nx : -1;
                if (j >= 0 && (w->mass[j] > 0 || w->body_at[j] != 0)) continue;
                if (j >= 0 && g->total[j] > 0 && tile_free(w, j)) {
                    float ti = s->t[i];
                    float tg = gas_temperature(g, j);
                    float cg = gas_heat_capacity(g, j), ci = capacity_of(w, m, i);
                    float pf = sqrtf(cs_minf(1.0f, gas_pressure(g, j, w->cell_volume) / 101325.0f));
                    float q = h_gas * pf * (tg - ti) * h;
                    float q_max = cs_minf(fabsf(tg - ti) * ci * cg / (ci + cg), MAX_GAS_DT_PER_EXCHANGE * cg);
                    if (fabsf(q) > q_max) q = q > 0 ? q_max : -q_max;
                    s->de[i] += q;
                    g->en[j] -= q;
                    if (fabsf(q) > wake_floor * fabsf(g->en[j])) gas_wake_cell(w, tiles, j);
                }
                else if ((sees_space[i] & (1u << f)) != 0 && !(j < 0 && amb_kind_at(w, amb_kind, x, y, DXs[f], DYs[f]) != SS_AMB_VACUUM)) {
                    float t = s->t[i];
                    float eps = m->emissivity[w->mat[i]];
                    float q = eps * SIGMA * (t * t * t * t - ta * ta * ta * ta) * area * h;
                    float ci = capacity_of(w, m, i);
                    float q_max = cs_maxf(0, (t - ta) * ci * 0.5f);
                    if (q > q_max) q = q_max;
                    s->de[i] -= q;
                    lost += q;
                }
            }
        }
        /* D: apply */
#pragma omp parallel for num_threads(nt) schedule(static)
        for (int i = 0; i < n; i++) {
            if (!(s->flag[i] & F_COND)) continue;
            float de = s->de[i];
            if (de == 0) continue;
            w->energy[i] += de;
            float t = cell_t(w, m, i);
            s->t[i] = t;
            if (t > w->peak_t[i]) w->peak_t[i] = t;
            s->c[i] = capacity_of(w, m, i);
        }
    }
    out->lost_energy = lost;

    /* Cells PhaseChanges has to visit (C# walks every condensed cell; the others do nothing there).
     * Surface exchange of a material can move mass only if one of its cells has a saturation pressure above zero, or
     * its vapour is already in a gas cell next to one of them (vapour of m comes only from cells of m, and a cell's
     * temperature changes in PhaseChanges only through its own exchange). Materials with neither, such as rock at
     * room temperature (Psat underflows to 0), are left out of the walk: the C# loop does nothing for them. */
    uint8_t mat_active[1024];
    int mcount = m->count < 1024 ? m->count : 1024;
    memset(mat_active, 0, sizeof mat_active);
    if (m->count > 1024) memset(mat_active, 1, sizeof mat_active); /* (never: keep every material) */
#pragma omp parallel for num_threads(nt) schedule(static)
    for (int i = 0; i < n; i++) {
        if ((s->flag[i] & (F_COND | F_SURF)) != (F_COND | F_SURF)) continue;
        int id = w->mat[i];
        if (id >= mcount || mat_active[id] || !(latent_vapour[id] > 0 && molar_mass[id] > 0)) continue;
        int x = i % W, y = i / W;
        float t = mat_temperature_from_e(m, id, w->energy[i] / w->mass[i]);
        int slot = species_index[id];
        int act = 0;
        for (int f = 0; f < 4 && !act; f++) {
            int nx = x + DXs[f], ny = y + DYs[f];
            if ((unsigned)nx >= (unsigned)W || (unsigned)ny >= (unsigned)H) continue;
            int j = ny * W + nx;
            if (!(w->kind[j] == SS_EMPTY && w->body_at[j] == 0 && tile_free(w, j))) continue;
            if (psat(m, latent_vapour, molar_mass, id, t) > 0 || (slot >= 0 && slot < g->ns && g->rho[slot][j] > 0)) act = 1;
        }
        if (act) {
#pragma omp atomic write
            mat_active[id] = 1;
        }
    }
    int nc = 0;
    {
        int chunks = nt;
        int counts[256];
        if (chunks > 256) chunks = 256;
#pragma omp parallel num_threads(chunks)
        {
#ifdef _OPENMP
            int tid = omp_get_thread_num(), nth = omp_get_num_threads();
#else
            int tid = 0, nth = 1;
#endif
            int i0 = (int)((long)n * tid / nth), i1 = (int)((long)n * (tid + 1) / nth);
            int pass;
            int base = 0;
            for (pass = 0; pass < 2; pass++) {
                int cnt = 0;
                for (int i = i0; i < i1; i++) {
                    if (!(s->flag[i] & F_COND)) continue;
                    int id = w->mat[i];
                    int k = w->kind[i];
                    float e = w->energy[i] / w->mass[i];
                    float lf = mat_liquid_fraction(m, id, e);
                    int cand = (k == SS_SOLID && lf >= 0.5f) || (k == SS_LIQUID && lf < 0.5f);
                    int lv = latent_vapour[id] > 0;
                    if (!cand && k == SS_LIQUID && lv) cand = 1;
                    if (!cand && lv && molar_mass[id] > 0 && (id >= mcount || mat_active[id])) {
                        int x = i % W, y = i / W;
                        for (int f = 0; f < 4 && !cand; f++) {
                            int nx = x + DXs[f], ny = y + DYs[f];
                            if ((unsigned)nx >= (unsigned)W || (unsigned)ny >= (unsigned)H) continue;
                            int j = ny * W + nx;
                            if (w->kind[j] == SS_EMPTY && w->body_at[j] == 0 && tile_free(w, j)) cand = 1;
                        }
                    }
                    if (!cand) continue;
                    if (pass == 1) s->candidates[base + cnt] = i;
                    cnt++;
                }
                if (pass == 0) {
                    counts[tid] = cnt;
#pragma omp barrier
                    for (int q = 0; q < tid; q++) base += counts[q];
#pragma omp barrier
#pragma omp single
                    {
                        int tot = 0;
                        for (int q = 0; q < nth; q++) tot += counts[q];
                        nc = tot;
                    }
                }
            }
        }
    }
    out->n_candidates = nc;
    return 0;
}
