/*
 * Event solver (Simulation.Particles.cs) in C: SolveBond, SolveContact and ApplyPair (the Gauss-Seidel passes of a
 * sub-step), PrepareBond/BondCaps and PostSubstep's bond test. Same operations in the same order as the C# code, so
 * the same floats. TryRelease's quick answer (the hold of a pinned end is enough) is computed here with HoldCapacity;
 * every other case (asleep ends, releases) goes back to the C# TryRelease through c->release, on the same thread.
 */
#include <stddef.h>
#include "common.h"

#include <time.h>
/* Diagnostics (process totals): bonds, contacts, try_release, hold_capacity, callbacks, solve cpu ns, solve wall ns. */
static int64_t es_stats[8];
static __thread int64_t es_tl[5];
void ss_solve_stats(int64_t *out) { for (int k = 0; k < 8; k++) out[k] = __atomic_load_n(&es_stats[k], __ATOMIC_RELAXED); }
static int64_t es_ns(clockid_t id) { struct timespec t; clock_gettime(id, &t); return (int64_t)t.tv_sec * 1000000000 + t.tv_nsec; }

static const int DX8[8] = {1, 1, 0, -1, -1, -1, 0, 1};
static const int DY8[8] = {0, 1, 1, 1, 0, -1, -1, -1};

/* Math.Clamp(float): min > max throws in C# (never here: capacities are >= 0). */
SS_INLINE float cs_clampf(float v, float lo, float hi)
{
    if (v < lo) return lo;
    if (v > hi) return hi;
    return v;
}

SS_INLINE float inv_mass(const ss_esolve *c, int i) { return (c->flags[i] & SS_PF_PINNED) ? 0 : 1.0f / c->m[i]; }

/* MaterialDef.StrengthScale */
SS_INLINE float strength_scale(const ss_esolve *c, int id, float t)
{
    float s0 = c->soften_k[id], mk = c->mats->melt_k[id];
    if (t <= s0) return 1;
    if (t >= mk) return 0;
    return 1 - (t - s0) / cs_maxf(1e-9f, mk - s0);
}

/* Simulation.HoldCapacity */
static float hold_capacity(const ss_esolve *c, int i, int strip)
{
    es_tl[3]++;
    int mi = c->mat[i];
    float scale = strength_scale(c, mi, mat_temperature_from_e(c->mats, mi, c->e[i] / c->m[i])) * c->bond_scale[i];
    float cap = 0;
    const int32_t *slots = c->bond_slots + (size_t)i * SS_MAX_BONDS_PER_PARTICLE;
    for (int s = 0; s < SS_MAX_BONDS_PER_PARTICLE; s++) {
        int k = slots[s];
        if (k < 0 || !c->b_alive[k]) continue;
        int j = c->b_a[k] == i ? c->b_b[k] : c->b_a[k];
        int pj = strip ? c->pin_snap[j] != 0 : (c->flags[j] & SS_PF_PINNED) != 0;
        if (!pj) continue;
        cap += c->yield_pa[mi] * c->b_area[k] * c->b_weib[k];
    }
    int cc = c->origin[i];
    if (cc >= 0) {
        int cx = cc % c->w, cy = cc / c->w;
        float left = c->ox + cx * c->cell, top = c->oy + (c->hgt - cy) * c->cell;
        float s0 = c->s[i];
        int atW = c->x[i] - left < s0, atE = left + c->cell - c->x[i] < s0, atN = top - c->y[i] < s0,
            atS = c->y[i] - (top - c->cell) < s0;
        uint8_t rb = c->region_bonds[cc];
        for (int d = 0; d < 8; d++) {
            if ((rb & (1 << d)) == 0) continue;
            int nx = cx + DX8[d], ny = cy + DY8[d];
            if ((unsigned)nx >= (unsigned)c->w || (unsigned)ny >= (unsigned)c->hgt) continue;
            if (c->tile_owner[(ny / c->tile_size) * c->tiles_x + nx / c->tile_size] != 0) continue;
            int face = (DX8[d] == 0 || (DX8[d] > 0 ? atE : atW)) && (DY8[d] == 0 || (DY8[d] > 0 ? atS : atN));
            if (!face) continue;
            float frac = (d & 1) ? c->diag_frac : c->axial_frac;
            cap += c->yield_pa[mi] * frac * s0 * c->depth;
        }
    }
    return cap * scale;
}

/* TryRelease: answered here when the hold suffices, else by the C# code. */
SS_INLINE int try_release(const ss_esolve *c, int i, float jx, float jy, int strip)
{
    es_tl[2]++;
    float ax = c->absx[i] + jx, ay = c->absy[i] + jy;
    float need = sqrtf(ax * ax + ay * ay);
    if (c->flags[i] & SS_PF_ASLEEP) {
        float wake = (c->flags[i] & SS_PF_LIQUID) ? c->liquid_wake_speed : c->wake_speed;
        if (need <= wake * c->m[i]) return 0; /* too weak to move it: the frame takes it */
        /* Loose matter wakes whole (C#); structure that came to rest answers like structure (below). */
        if ((c->flags[i] & SS_PF_FROM_ANCHORED) == 0) { es_tl[4]++; return c->release(i, jx, jy) != 0; }
    }
    if (need <= hold_capacity(c, i, strip) * c->h) return 0;
    es_tl[4]++;
    return c->release(i, jx, jy) != 0;
}

/* ApplyPair */
SS_INLINE void apply_pair(const ss_esolve *c, ss_eledger *led, int i, int j, float ix, float iy, float wi, float wj)
{
    if (wi > 0) { c->vx[i] += ix * wi; c->vy[i] += iy * wi; }
    else {
        c->absx[i] += ix; c->absy[i] += iy;
        float l = c->x[i] * iy - c->y[i] * ix;
        if (!led->strip) { led->px += ix; led->py += iy; led->l += l; }
        else { led->fpx += ix; led->fpy += iy; led->fl += l; }
    }
    if (wj > 0) { c->vx[j] -= ix * wj; c->vy[j] -= iy * wj; }
    else {
        c->absx[j] -= ix; c->absy[j] -= iy;
        float l = c->x[j] * iy - c->y[j] * ix;
        if (!led->strip) { led->px -= ix; led->py -= iy; led->l -= l; }
        else { led->fpx -= ix; led->fpy -= iy; led->fl -= l; }
    }
}

static void solve_bond(const ss_esolve *c, ss_eledger *led, int k)
{
    int i = c->b_a[k], j = c->b_b[k];
    float wi = inv_mass(c, i), wj = inv_mass(c, j);
    if (wi + wj == 0) return;
    float dx = c->x[j] - c->x[i], dy = c->y[j] - c->y[i];
    float L = sqrtf(dx * dx + dy * dy);
    if (L < 1e-12f) return;
    float nx = dx / L, ny = dy / L;
    float vrel = (c->vx[j] - c->vx[i]) * nx + (c->vy[j] - c->vy[i]) * ny;
    if (vrel == 0) return;
    float capT = c->b_cap_t[k], capC = c->b_cap_c[k];
    float acc = c->b_acc[k];
    float jneed = vrel / (wi + wj);
    float J = cs_clampf(acc + jneed, -capC, capT) - acc;
    if ((wi == 0 && try_release(c, i, J * nx, J * ny, led->strip)) || (wj == 0 && try_release(c, j, -J * nx, -J * ny, led->strip))) {
        wi = inv_mass(c, i); wj = inv_mass(c, j);
        jneed = vrel / (wi + wj);
        J = cs_clampf(acc + jneed, -capC, capT) - acc;
    }
    if (jneed > 0) J = cs_clampf(J, 0, jneed); else J = cs_clampf(J, jneed, 0);
    if (fabsf(J) < fabsf(jneed) * (1 - 1e-9f)) c->b_yielded[k] = 1;
    if (J == 0) return;
    c->b_acc[k] = acc + J;
    apply_pair(c, led, i, j, J * nx, J * ny, wi, wj);
    float loss = J * vrel - 0.5f * J * J * (wi + wj);
    if (loss > 0) { c->e[i] += 0.5f * loss; c->e[j] += 0.5f * loss; }
}

static void solve_contact(const ss_esolve *c, ss_eledger *led, int i, int j)
{
    float wi = inv_mass(c, i), wj = inv_mass(c, j);
    if (wi + wj == 0) return;
    int li = (c->flags[i] & SS_PF_LIQUID) != 0, lj = (c->flags[j] & SS_PF_LIQUID) != 0;
    if (li && (wj == 0 || lj)) c->held_touch[i] = c->pstep;
    if (lj && (wi == 0 || li)) c->held_touch[j] = c->pstep;
    float dx = c->x[j] - c->x[i], dy = c->y[j] - c->y[i];
    float d = sqrtf(dx * dx + dy * dy);
    float nx, ny;
    if (d < 1e-12f) {
        float rvx = c->vx[i] - c->vx[j], rvy = c->vy[i] - c->vy[j], rv = sqrtf(rvx * rvx + rvy * rvy);
        if (rv < 1e-12f) return;
        nx = rvx / rv; ny = rvy / rv;
    } else { nx = dx / d; ny = dy / d; }
    float rc = c->cf * 0.5f * (c->s[i] + c->s[j]);
    float gap = d - rc;
    float vn = (c->vx[j] - c->vx[i]) * nx + (c->vy[j] - c->vy[i]) * ny;
    float target;
    int touching = gap <= 0;
    int mi = c->mat[i], mj = c->mat[j];
    if (!touching) target = -gap / c->h;
    else {
        float e = 0;
        if (-vn < c->pair_yield_v[mi * c->nmat + mj])
            e = sqrtf(cs_maxf(0, c->restitution[mi] * c->restitution[mj]));
        target = cs_maxf(0, -e * vn);
    }
    if (vn >= target) return;
    float J = (target - vn) / (wi + wj);
    if (wi == 0 && try_release(c, i, -J * nx, -J * ny, led->strip)) { wi = inv_mass(c, i); J = (target - vn) / (wi + wj); }
    if (wj == 0 && try_release(c, j, J * nx, J * ny, led->strip)) { wj = inv_mass(c, j); J = (target - vn) / (wi + wj); }
    apply_pair(c, led, i, j, -J * nx, -J * ny, wi, wj);
    float loss = -0.5f * J * (vn + target);
    if (touching) {
        if (-vn > c->settle_speed) { c->last_contact[i] = c->pstep; c->last_contact[j] = c->pstep; }
        if (wj == 0 && i < c->held_len) c->held_touch[i] = c->pstep;
        if (wi == 0 && j < c->held_len) c->held_touch[j] = c->pstep;
        float mu = sqrtf(c->friction[mi] * c->friction[mj]);
        float tx = -ny, ty = nx;
        float vt = (c->vx[j] - c->vx[i]) * tx + (c->vy[j] - c->vy[i]) * ty;
        float jt = cs_clampf(-vt / (wi + wj), -mu * J, mu * J);
        if (jt != 0) {
            apply_pair(c, led, i, j, -jt * tx, -jt * ty, wi, wj);
            loss += -(jt * vt + 0.5f * jt * jt * (wi + wj));
        }
    }
    if (loss > 0) { c->e[i] += 0.5f * loss; c->e[j] += 0.5f * loss; }
}

int ss_solve_pass(const ss_esolve *c, const int32_t *bonds, int32_t nb, const int32_t *pairs, int32_t np,
                  int32_t first_iter, ss_eledger *led)
{
    if (!c || !led || (!bonds && nb > 0) || !c->release) return -1;
    (void)first_iter;
    int64_t cpu0 = es_ns(CLOCK_THREAD_CPUTIME_ID), wall0 = es_ns(CLOCK_MONOTONIC);
    for (int k = 0; k < 5; k++) es_tl[k] = 0;
    for (int n = 0; n < nb; n++) solve_bond(c, led, bonds[n]);
    if (pairs)
        for (int n = 0; n < np; n++) { int p = pairs[n]; solve_contact(c, led, c->pair_i[p], c->pair_j[p]); }
    else
        for (int p = 0; p < np; p++) solve_contact(c, led, c->pair_i[p], c->pair_j[p]);
    es_tl[0] = nb; es_tl[1] = np;
    for (int k = 0; k < 5; k++) __atomic_fetch_add(&es_stats[k], es_tl[k], __ATOMIC_RELAXED);
    __atomic_fetch_add(&es_stats[5], es_ns(CLOCK_THREAD_CPUTIME_ID) - cpu0, __ATOMIC_RELAXED);
    __atomic_fetch_add(&es_stats[6], es_ns(CLOCK_MONOTONIC) - wall0, __ATOMIC_RELAXED);
    return 0;
}

/* PrepareBond (BondCaps) */
SS_INLINE void prepare_bond(const ss_esolve *c, int k)
{
    int i = c->b_a[k], j = c->b_b[k];
    float dx = c->x[j] - c->x[i], dy = c->y[j] - c->y[i];
    float L = sqrtf(dx * dx + dy * dy);
    int mi = c->mat[i], mj = c->mat[j];
    int md = c->yield_pa[mi] <= c->yield_pa[mj] ? mi : mj;
    float ti = mat_temperature_from_e(c->mats, mi, c->e[i] / c->m[i]);
    float tj = mat_temperature_from_e(c->mats, mj, c->e[j] / c->m[j]);
    float scale = cs_minf(strength_scale(c, mi, ti), strength_scale(c, mj, tj)) * cs_minf(c->bond_scale[i], c->bond_scale[j]);
    float strain = L / c->b_lorig[k] - 1;
    float hard = cs_clampf(fabsf(strain) / cs_maxf(1e-6f, c->failure_strain[md]), 0, 1);
    float flowT = c->yield_pa[md] + (c->tensile_pa[md] - c->yield_pa[md]) * hard;
    float a = c->b_area[k] * c->b_weib[k] * scale;
    float comp = cs_maxf(c->compressive_pa[md], c->yield_pa[md]);
    float crush = strain < 0 ? 1 / cs_maxf(0.05f, 1 + strain * 2) : 1;
    float capT = flowT * a, capC = comp * a * crush;
    c->b_cap_t[k] = capT * c->h; c->b_cap_c[k] = capC * c->h;
    c->b_acc[k] = 0; c->b_yielded[k] = 0;
}

int ss_prepare_bonds(const ss_esolve *c, const int32_t *bonds, int32_t nb, int32_t threads)
{
    if (!c || (!bonds && nb > 0)) return -1;
#ifdef _OPENMP
    if (threads > 1 && nb >= 32768) {
#pragma omp parallel for schedule(static) num_threads(threads)
        for (int n = 0; n < nb; n++) prepare_bond(c, bonds[n]);
        return 0;
    }
#endif
    (void)threads;
    for (int n = 0; n < nb; n++) prepare_bond(c, bonds[n]);
    return 0;
}

int ss_bond_failures(const ss_esolve *c, const int32_t *bonds, int32_t nb, int32_t *out)
{
    if (!c || (!bonds && nb > 0) || !out) return -1;
    int cnt = 0;
    for (int n = 0; n < nb; n++) {
        int k = bonds[n];
        if (!c->b_alive[k]) continue;
        int i = c->b_a[k], j = c->b_b[k];
        float dx = c->x[j] - c->x[i], dy = c->y[j] - c->y[i];
        float strain = sqrtf(dx * dx + dy * dy) / c->b_lorig[k] - 1;
        int mi = c->mat[i], mj = c->mat[j];
        float ef = cs_minf(c->failure_strain[mi], c->failure_strain[mj]) * c->b_weib[k];
        int fail = strain > ef || strain < -cs_minf(0.5f, 3 * ef) || strain > 1.0f;
        if (!fail && ((c->flags[i] | c->flags[j]) & SS_PF_LIQUID) != 0) fail = 1;
        if (fail) out[cnt++] = k;
    }
    return cnt;
}

/* ------------------------------------------------------------------ PartitionConstraints, dynamic list */

#define SS_NSTRIPS 8

SS_INLINE int strip_of(const ss_esolve *c, const float *edges, int along_x, int i)
{
    float v = along_x ? c->x[i] : c->y[i];
    if (!(v >= edges[0]) || v >= edges[SS_NSTRIPS]) return -1;
    int s = 0;
    while (s < SS_NSTRIPS - 1 && v >= edges[s + 1]) s++;
    return s;
}

/* (int)f in C# (.NET 9+: saturating, NaN -> 0) */
SS_INLINE int cs_f2i(float f)
{
    if (f != f) return 0;
    if (f >= 2147483648.0f) return INT32_MAX;
    if (f <= -2147483648.0f) return INT32_MIN;
    return (int)f;
}

int ss_partition(const ss_esolve *c, const int32_t *dyn, int32_t nd, const int32_t *bonds, int32_t nb, int32_t np,
                 int32_t min_particles, float *edges, int32_t *along_x, uint8_t *pin_snap, int32_t *bond_out,
                 int32_t *bond_off, int32_t *pair_out, int32_t *pair_off)
{
    if (!c || !edges || !along_x) return -1;
    if (min_particles <= 0 || nd < min_particles) return 0;
    float minX = 3.40282347e+38f, maxX = -3.40282347e+38f, minY = 3.40282347e+38f, maxY = -3.40282347e+38f;
    for (int q = 0; q < nd; q++) {
        int i = dyn[q];
        minX = cs_minf(minX, c->x[i]); maxX = cs_maxf(maxX, c->x[i]);
        minY = cs_minf(minY, c->y[i]); maxY = cs_maxf(maxY, c->y[i]);
    }
    int ax = maxX - minX >= maxY - minY;
    float a0 = ax ? minX : minY, ext = ax ? maxX - minX : maxY - minY;
    if (!(ext > 0)) return 0;
    enum { NB = 512 };
    int32_t hist[NB];
    for (int b = 0; b < NB; b++) hist[b] = 0;
    float inv = NB / ext;
    for (int q = 0; q < nd; q++) {
        int i = dyn[q];
        float v = ax ? c->x[i] : c->y[i];
        int b = cs_f2i((v - a0) * inv);
        hist[b < NB - 1 ? b : NB - 1]++;
    }
    edges[0] = a0 - 1e-3f * c->cell;
    int acc = 0, sIdx = 1, n = nd;
    for (int b = 0; b < NB && sIdx < SS_NSTRIPS; b++) {
        acc += hist[b];
        while (sIdx < SS_NSTRIPS && acc >= (int64_t)n * sIdx / SS_NSTRIPS) edges[sIdx++] = a0 + (b + 1) / inv;
    }
    while (sIdx < SS_NSTRIPS) edges[sIdx++] = a0 + ext;
    edges[SS_NSTRIPS] = a0 + ext + 1e-3f * c->cell;
    *along_x = ax;
    for (int i = 0; i < c->count; i++) pin_snap[i] = (c->flags[i] & SS_PF_PINNED) != 0;
    /* counting sort by strip (8 = edge), stable */
    int32_t cnt[SS_NSTRIPS + 1];
    for (int s = 0; s <= SS_NSTRIPS; s++) cnt[s] = 0;
    for (int m = 0; m < nb; m++) {
        int k = bonds[m];
        int sa = strip_of(c, edges, ax, c->b_a[k]);
        int st = sa >= 0 && sa == strip_of(c, edges, ax, c->b_b[k]) ? sa : SS_NSTRIPS;
        cnt[st]++;
    }
    bond_off[0] = 0;
    for (int s = 0; s <= SS_NSTRIPS; s++) bond_off[s + 1] = bond_off[s] + cnt[s];
    for (int s = 0; s <= SS_NSTRIPS; s++) cnt[s] = bond_off[s];
    for (int m = 0; m < nb; m++) {
        int k = bonds[m];
        int sa = strip_of(c, edges, ax, c->b_a[k]);
        int st = sa >= 0 && sa == strip_of(c, edges, ax, c->b_b[k]) ? sa : SS_NSTRIPS;
        bond_out[cnt[st]++] = k;
    }
    for (int s = 0; s <= SS_NSTRIPS; s++) cnt[s] = 0;
    for (int p = 0; p < np; p++) {
        int sa = strip_of(c, edges, ax, c->pair_i[p]);
        int st = sa >= 0 && sa == strip_of(c, edges, ax, c->pair_j[p]) ? sa : SS_NSTRIPS;
        cnt[st]++;
    }
    pair_off[0] = 0;
    for (int s = 0; s <= SS_NSTRIPS; s++) pair_off[s + 1] = pair_off[s] + cnt[s];
    for (int s = 0; s <= SS_NSTRIPS; s++) cnt[s] = pair_off[s];
    for (int p = 0; p < np; p++) {
        int sa = strip_of(c, edges, ax, c->pair_i[p]);
        int st = sa >= 0 && sa == strip_of(c, edges, ax, c->pair_j[p]) ? sa : SS_NSTRIPS;
        pair_out[cnt[st]++] = p;
    }
    return 1;
}

int ss_collect_dyn(const ss_esolve *c, int32_t *dyn, int32_t *nd, int32_t *bonds, int32_t *nb, int32_t *stamp, int32_t gen)
{
    if (!c || !dyn || !nd || !bonds || !nb || !stamp) return -1;
    int n = 0, m = 0;
    for (int i = 0; i < c->count; i++)
        if ((c->flags[i] & (SS_PF_DEAD | SS_PF_PINNED)) == 0) dyn[n++] = i;
    for (int q = 0; q < n; q++) {
        const int32_t *slots = c->bond_slots + (size_t)dyn[q] * SS_MAX_BONDS_PER_PARTICLE;
        for (int s = 0; s < SS_MAX_BONDS_PER_PARTICLE; s++) {
            int k = slots[s];
            if (k < 0 || !c->b_alive[k] || stamp[k] == gen) continue;
            stamp[k] = gen;
            bonds[m++] = k;
            c->b_acc[k] = 0;
        }
    }
    *nd = n; *nb = m;
    return 0;
}

/* ------------------------------------------------------------------ PostSubstep particle loop (fast part) */

int ss_post_scan(const ss_esolve *c, float *peak_t, const int32_t *ev, const uint8_t *kind, const int32_t *body_at,
                 const int32_t *dyn, int32_t start, int32_t nd, float x0, float y0, float x1, float y1,
                 float liquid_grow_speed)
{
    if (!c || !peak_t || !ev || !kind || !body_at || (!dyn && nd > 0)) return -1;
    const ss_mats *mt = c->mats;
    float lg2 = liquid_grow_speed * liquid_grow_speed;
    for (int q = start; q < nd; q++) {
        int i = dyn[q];
        uint8_t f = c->flags[i];
        if (f & SS_PF_DEAD) continue;
        float x = c->x[i], y = c->y[i];
        if (x < x0 || x >= x1 || y < y0 || y >= y1) return q;
        /* PhaseChange */
        float m = c->m[i];
        if (m > 0) {
            int id = c->mat[i];
            float e = c->e[i] / m;
            float t = mat_temperature_from_e(mt, id, e);
            if (t > peak_t[i]) peak_t[i] = t;
            if (e > mt->e_boil_start[id]) return q;
            c->flags[i] = f = (uint8_t)(f & ~SS_PF_VAPOUR);
            float lf = mat_liquid_fraction(mt, id, e);
            if ((f & SS_PF_LIQUID) == 0 && lf >= 0.5f) return q;
            else if ((f & SS_PF_LIQUID) != 0 && lf < 0.5f) c->flags[i] = f = (uint8_t)(f & ~SS_PF_LIQUID);
        }
        /* GrowRegionNear */
        int cx = cs_f2i(floorf((x - c->ox) / c->cell)), cy = cs_f2i(floorf(c->hgt - (y - c->oy) / c->cell));
        if ((unsigned)cx >= (unsigned)c->w || (unsigned)cy >= (unsigned)c->hgt) continue;
        int evi = ev[i];
        float vx = c->vx[i], vy = c->vy[i];
        float v2 = vx * vx + vy * vy;
        if ((f & SS_PF_LIQUID) != 0 && v2 < lg2) continue;
        int reach = 1 + cs_f2i(cs_minf(3, sqrtf(v2) * 1e-4f));
        int ts = c->tile_size, tx = c->tiles_x;
        const int32_t *own = c->tile_owner;
        {
            int xa = cx - reach > 0 ? cx - reach : 0, xb = cx + reach < c->w - 1 ? cx + reach : c->w - 1;
            int ya = cy - reach > 0 ? cy - reach : 0, yb = cy + reach < c->hgt - 1 ? cy + reach : c->hgt - 1;
            if (own[(ya / ts) * tx + xa / ts] == evi && own[(ya / ts) * tx + xb / ts] == evi &&
                own[(yb / ts) * tx + xa / ts] == evi && own[(yb / ts) * tx + xb / ts] == evi)
                continue;
        }
        for (int dy = -reach; dy <= reach; dy++)
            for (int dx = -reach; dx <= reach; dx++) {
                int gx = cx + dx, gy = cy + dy;
                if ((unsigned)gx >= (unsigned)c->w || (unsigned)gy >= (unsigned)c->hgt) continue;
                int t = (gy / ts) * tx + gx / ts;
                if (own[t] == evi) continue;
                int cc = gy * c->w + gx;
                if (kind[cc] == 0 && body_at[cc] == 0 && own[t] == 0) continue;
                return q;
            }
    }
    return nd;
}
