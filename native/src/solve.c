/*
 * Event solver (Simulation.Particles.cs) in C: SolveBond, SolveContact and ApplyPair (the Gauss-Seidel passes of a
 * sub-step), PrepareBond/BondCaps and PostSubstep's bond test. Same operations in the same order as the C# code, so
 * the same floats. TryRelease's quick answer (the hold of a pinned end is enough) is computed here with HoldCapacity;
 * every other case (asleep ends, releases) goes back to the C# TryRelease through c->release, on the same thread.
 */
#include <stddef.h>
#include "common.h"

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
    if (c->flags[i] & SS_PF_ASLEEP) return c->release(i, jx, jy) != 0;
    float ax = c->absx[i] + jx, ay = c->absy[i] + jy;
    float need = sqrtf(ax * ax + ay * ay);
    if (need <= hold_capacity(c, i, strip) * c->h) return 0;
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
    for (int n = 0; n < nb; n++) solve_bond(c, led, bonds[n]);
    if (pairs)
        for (int n = 0; n < np; n++) { int p = pairs[n]; solve_contact(c, led, c->pair_i[p], c->pair_j[p]); }
    else
        for (int p = 0; p < np; p++) solve_contact(c, led, c->pair_i[p], c->pair_j[p]);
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
