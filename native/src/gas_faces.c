/*
 * Gas face fluxes of due tiles (Simulation.GasFlow.cs FaceTile, Face, Riemann, WallFlux, SleepingFaceBalance and
 * Simulation.Ambient.cs AmbientFace), the scatter variant: each face adds its flux straight into the _d arrays of its
 * two cells. Tiles of one colour are two apart, so their writes never meet and they run in parallel; within a tile
 * the faces are visited in the C# order and every expression keeps the C# operand order (no contraction), so the
 * sums are the same floats as the C# path.
 *
 * A tile with a rigid body cell within one cell of it is not done here (a free body takes a push, which the C# side
 * records and applies); it is listed in `skipped` and the caller runs the C# FaceTile for it.
 */
#include <stdlib.h>
#include <string.h>
#include "common.h"

#define ACC_INJ_MASS 0
#define ACC_INJ_ENERGY 1
#define ACC_INJ_PX 2
#define ACC_INJ_PY 3
#define ACC_INJ_L 4
#define ACC_ANCHOR_PX 5
#define ACC_ANCHOR_PY 6
#define ACC_ANCHOR_L 7

typedef struct fctx {
    const ss_gas_face_ctx *c;
    double *acc;
} fctx;

SS_INLINE int is_sink(const ss_gas_face_ctx *c, int i)
{
    return c->sink != NULL && (c->sink[i] || (c->thin_stamp != NULL && c->thin_stamp[i] == c->thin_gen));
}

SS_INLINE float potential(const ss_gas_face_ctx *c, float x, float y)
{
    const ss_gravity *g = &c->grav;
    switch (g->kind) {
    case SS_GRAV_UNIFORM: return -(g->gx * x + g->gy * y);
    case SS_GRAV_POINT: { float dx = g->gcx - x, dy = g->gcy - y; return g->gmag * sqrtf(dx * dx + dy * dy); }
    default: return 0;
    }
}

SS_INLINE void touch(const ss_gas_face_ctx *c, int i) { c->d_stamp[i] = c->d_gen; }

SS_INLINE int tile_of(const ss_gas_face_ctx *c, int x, int y) { return (y / c->tile_size) * c->tiles_x + x / c->tile_size; }

SS_INLINE int face_mine(const ss_gas_face_ctx *c, int t, int tn, int east_or_south)
{
    return !c->active[tn] || c->tile_level[t] > c->tile_level[tn] || (east_or_south && c->tile_level[t] == c->tile_level[tn]);
}

SS_INLINE int amb_index(const ss_gas_face_ctx *c, int x, int y, int dx, int dy)
{
    return dx < 0 ? y : dx > 0 ? c->h + y : dy < 0 ? 2 * c->h + x : 2 * c->h + c->w + x;
}

SS_INLINE float amb_y(const ss_gas_face_ctx *c, int s, int g) { return s < c->amb_ns ? c->amb_y[g * c->amb_ns + s] : 0; }

static void riemann(fctx *F, int l, int r, float nx, float ny, float h, float area, int x, int y, int dx, int dy)
{
    const ss_gas_face_ctx *c = F->c;
    const ss_gas_prim *gp = c->gp;
    const ss_gas *G = c->gas;
    int ns = G->ns;
    float rhoL = gp[l].rho, uL = gp[l].u * nx + gp[l].v * ny, tL = -gp[l].u * ny + gp[l].v * nx, pL = gp[l].p, cL = gp[l].c, gL = gp[l].h;
    float rhoR = 0, uR = 0, tR = 0, pR = 0, cR = 0, gR = gL;
    if (r >= 0) { rhoR = gp[r].rho; uR = gp[r].u * nx + gp[r].v * ny; tR = -gp[r].u * ny + gp[r].v * nx; pR = gp[r].p; cR = gp[r].c; gR = gp[r].h; }
    else if (r <= -2) {
        const ss_amb_ghost *ag = &c->amb[-2 - r];
        rhoR = ag->rho; pR = ag->p; cR = ag->c; gR = ag->h;
    }
    if (rhoL <= 0 && rhoR <= 0) return;
    float phiL = 0, phiR = 0, phiF = 0;
    float cxL = c->ox + (x + 0.5f) * c->cell, cyL = c->oy + ((c->h - y) - 0.5f) * c->cell;
    float fx = cxL + 0.5f * c->cell * nx, fy = cyL + 0.5f * c->cell * ny;
    float sclL = 1, sclR = 1, pLc = pL, pRc = pR;
    if (c->has_gravity) {
        phiL = gp[l].phi; phiF = potential(c, fx, fy);
        if (r >= 0) phiR = gp[r].phi;
        if (pL > 0) { float ps = cs_maxf(pL + rhoL * (phiL - phiF), 0.01f * pL); sclL = ps / pL; pL = ps; rhoL *= sclL; }
        if (r >= 0 && pR > 0) { float ps = cs_maxf(pR + rhoR * (phiR - phiF), 0.01f * pR); sclR = ps / pR; pR = ps; rhoR *= sclR; }
    }
    float rv = c->gas_min_density;
    if (rhoL < rv && rhoR < rv) return;
    float V = c->cell_volume;
    float EL = G->en[l] / V * sclL, ER = r >= 0 ? G->en[r] / V * sclR : r <= -2 ? c->amb[-2 - r].e : 0;
    if (r != -1 && rhoL >= rv && rhoR >= rv && c->low_mach) {
        float guR = r >= 0 ? gp[r].u : 0, gvR = r >= 0 ? gp[r].v : 0;
        float ma = cs_maxf(sqrtf(gp[l].u * gp[l].u + gp[l].v * gp[l].v) / cs_maxf(cL, 1e-9f),
                           sqrtf(guR * guR + gvR * gvR) / cs_maxf(cR, 1e-9f));
        float z = cs_minf(1.0f, ma);
        int smooth = ma < 0.3f && fabsf(pL - pR) < 0.05f * cs_maxf(pL, pR) && fabsf(uL - uR) < 0.1f * cs_minf(cL, cR);
        if (z < 1 && smooth) {
            float um = 0.5f * (uL + uR), du = 0.5f * z * (uL - uR);
            float uLn = um + du, uRn = um - du;
            EL += 0.5f * rhoL * (uLn * uLn - uL * uL); ER += 0.5f * rhoR * (uRn * uRn - uR * uR);
            uL = uLn; uR = uRn;
        }
    }
    float sL, sR;
    /* dust: pure particulate has no pressure, gamma 1, c 0 (same guard as the C# Riemann) */
    /* gamma - 1 floored at 0.1 (EscapeMinGm1 in GasFlow.cs): nearly-pure dust has gamma just above 1 */
    if (rhoR < rv) { sL = uL - cL; sR = uL + (gL > 1 ? 2 * cL / (gL - 1 > 0.1f ? gL - 1 : 0.1f) : 0); }
    else if (rhoL < rv) { sL = uR - (gR > 1 ? 2 * cR / (gR - 1 > 0.1f ? gR - 1 : 0.1f) : 0); sR = uR + cR; }
    else {
        float sq = sqrtf(rhoL), sqr = sqrtf(rhoR);
        float ur = (sq * uL + sqr * uR) / (sq + sqr);
        float cr = sqrtf((sq * cL * cL + sqr * cR * cR) / (sq + sqr) + 0.5f * sq * sqr / ((sq + sqr) * (sq + sqr)) * (uR - uL) * (uR - uL));
        sL = cs_minf(uL - cL, ur - cr); sR = cs_maxf(uR + cR, ur + cr);
    }
    float fm, fn, ft, fe;
    float wL = 0, wR = 0, wD = 0;
    int hllc_side = 0;
    float mL = rhoL * uL, mR = rhoR * uR;
    float ssc = 0;
    if (c->hllc && r != -1 && rhoL >= rv && rhoR >= rv && sL < sR) {
        float dl = rhoL * (sL - uL), dr = rhoR * (sR - uR), den = dl - dr;
        if (den != 0) {
            ssc = (pR - pL + uL * dl - uR * dr) / den;
            if (ssc > sL && ssc < sR) hllc_side = ssc >= 0 ? 1 : -1;
        }
    }
    if (hllc_side != 0) {
        int left = hllc_side > 0;
        float rk = left ? rhoL : rhoR, uk = left ? uL : uR, pk = left ? pL : pR, ek = left ? EL : ER, tk = left ? tL : tR;
        float sk = left ? sL : sR;
        float mk = rk * uk;
        fm = mk; fn = mk * uk + pk; fe = uk * (ek + pk);
        if ((left && sL < 0) || (!left && sR > 0)) {
            float rs = rk * (sk - uk) / (sk - ssc);
            /* dust: sk may equal uk in float (no sound speed); rs and the term are then 0 (as the C# Riemann) */
            float es = rs * (ek / rk + (ssc - uk) * (ssc + (sk != uk ? pk / (rk * (sk - uk)) : 0)));
            float skl = sk;
            fm += skl * (rs - rk); fn += skl * (rs * ssc - mk); fe += skl * (es - ek);
        }
        ft = fm * tk;
    } else {
        if (sL >= 0) wL = 1;
        else if (sR <= 0) wR = 1;
        else { float inv = 1 / (sR - sL); wL = sR * inv; wR = -sL * inv; wD = sL * sR * inv; }
        fm = wL * mL + wR * mR + wD * (rhoR - rhoL);
        fn = wL * (mL * uL + pL) + wR * (mR * uR + pR) + wD * (rhoR * uR - rhoL * uL);
        ft = wL * mL * tL + wR * mR * tR + wD * (rhoR * tR - rhoL * tL);
        fe = wL * uL * (EL + pL) + wR * uR * (ER + pR) + wD * (ER - EL);
    }
    float k = h * area;
    float dm = fm * k, dpn = fn * k, dpt = ft * k, de = fe * k;
    if (r >= 0) {
        int fl = dx == 1 ? 0 : dy == 1 ? 1 : dx == -1 ? 2 : 3;
        if (dm > 0) c->inflow[r] |= (uint8_t)(1 << ((fl + 2) & 3)); else if (dm < 0) c->inflow[l] |= (uint8_t)(1 << fl);
    }
    else if (r <= -2 && dm < 0) c->inflow[l] |= (uint8_t)(1 << (dx == 1 ? 0 : dy == 1 ? 1 : dx == -1 ? 2 : 3));
    float dpx = dpn * nx - dpt * ny, dpy = dpn * ny + dpt * nx;
    float corrL = (pL - pLc) * k, corrR = r >= 0 ? (pR - pRc) * k : 0;
    c->d_mx[l] += corrL * nx; c->d_my[l] += corrL * ny;
    if (r >= 0) { c->d_mx[r] -= corrR * nx; c->d_my[r] -= corrR * ny; }
    touch(c, l);
    float totL = G->total[l], totR = r >= 0 ? G->total[r] : r <= -2 ? 1 : 0;
    float invL = totL > 1e-30f ? 1 / totL : 0, invR = totR > 1e-30f ? 1 / totR : 0;
    for (int s = 0; s < ns; s++) {
        const float *arr = G->rho[s];
        float al = arr[l], ar = r >= 0 ? arr[r] : r <= -2 ? amb_y(c, s, -2 - r) : 0;
        if (al == 0 && ar == 0) continue;
        float yl = al != 0 ? al * invL : 0, yr = ar != 0 ? ar * invR : 0; /* as the C# Riemann: 0, not 0 * inf */
        float fs = hllc_side > 0 ? fm * yl * k : hllc_side < 0 ? fm * yr * k
            : (wL * mL * yl + wR * mR * yr + wD * (rhoR * yr - rhoL * yl)) * k;
        c->d_rho[s][l] -= fs;
        if (r >= 0) c->d_rho[s][r] += fs;
    }
    c->d_mx[l] -= dpx; c->d_my[l] -= dpy; c->d_en[l] -= de + dm * (phiF - phiL);
    if (r >= 0) {
        touch(c, r);
        c->d_mx[r] += dpx; c->d_my[r] += dpy; c->d_en[r] += de - dm * (phiR - phiF);
    } else {
        double *a = F->acc;
        a[ACC_INJ_MASS] -= dm; a[ACC_INJ_ENERGY] -= de + dm * phiF;
        a[ACC_INJ_PX] -= dpx; a[ACC_INJ_PY] -= dpy; a[ACC_INJ_L] -= fx * dpy - fy * dpx;
    }
}

/* Reflecting wall at rest (no body here: such tiles go to the C# side). */
static void wall_flux(fctx *F, int g, float nx, float ny, float h, float area)
{
    const ss_gas_face_ctx *c = F->c;
    const ss_gas_prim *gp = c->gp;
    float rho = gp[g].rho;
    if (rho <= 0) return;
    float un = gp[g].u * nx + gp[g].v * ny, p = gp[g].p, cs = gp[g].c;
    int gx = g % c->w, gy = g / c->w;
    float cx = c->ox + (gx + 0.5f) * c->cell, cy = c->oy + ((c->h - gy) - 0.5f) * c->cell;
    float fx = cx + 0.5f * c->cell * nx, fy = cy + 0.5f * c->cell * ny;
    float pc = p;
    if (c->has_gravity && p > 0) {
        float ps = cs_maxf(p + rho * (gp[g].phi - potential(c, fx, fy)), 0.01f * p);
        rho *= ps / p; p = ps;
    }
    float s = fabsf(un) + cs;
    float fn = p + rho * un * un + s * rho * un;
    if (fn < 0) fn = 0;
    float j = fn * h * area;
    float corr = (p - pc) * h * area;
    touch(c, g);
    c->d_mx[g] -= j * nx - corr * nx; c->d_my[g] -= j * ny - corr * ny;
    double *a = F->acc;
    a[ACC_ANCHOR_PX] += j * nx; a[ACC_ANCHOR_PY] += j * ny; a[ACC_ANCHOR_L] += fx * j * ny - fy * j * nx;
}

static void sleeping_face_balance(fctx *F, int j, float nx, float ny, float k)
{
    const ss_gas_face_ctx *c = F->c;
    const ss_gas_prim *gp = c->gp;
    const ss_gas *G = c->gas;
    float rho = gp[j].rho;
    if (rho < c->gas_min_density) return;
    float V = c->cell_volume;
    float un = gp[j].u * nx + gp[j].v * ny, p = gp[j].p;
    float fm = rho * un * k;
    touch(c, j);
    c->d_mx[j] += (rho * un * gp[j].u + p * nx) * k;
    c->d_my[j] += (rho * un * gp[j].v + p * ny) * k;
    c->d_en[j] += (G->en[j] / V + p) * un * k;
    float tot = G->total[j];
    for (int s = 0; s < G->ns; s++) c->d_rho[s][j] += fm * G->rho[s][j] / tot;
}

/* AmbientFace: 1 if the face was handled (gas or wall ghost), 0 for a vacuum ghost. */
static int ambient_face(fctx *F, int cc, int x, int y, int dx, int dy, int c_open, float h, float area)
{
    const ss_gas_face_ctx *c = F->c;
    int g = amb_index(c, x, y, dx, dy);
    int k = c->amb[g].kind;
    if (k == SS_AMB_VACUUM) return 0;
    if (!c_open) return 1;
    float nwx = (float)dx, nwy = (float)(-dy);
    if (k == SS_AMB_GAS) riemann(F, cc, -2 - g, nwx, nwy, h, area, x, y, dx, dy);
    else if (c->gas->total[cc] > 0) wall_flux(F, cc, nwx, nwy, h, area);
    return 1;
}

static void face(fctx *F, int cc, int x, int y, int dx, int dy, float h, float area)
{
    const ss_gas_face_ctx *c = F->c;
    const ss_gas *G = c->gas;
    int nx = x + dx, ny = y + dy;
    int c_open = c->open[cc] != 0;
    int in_grid = (unsigned)nx < (unsigned)c->w && (unsigned)ny < (unsigned)c->h;
    int j = in_grid ? ny * c->w + nx : -1;
    if (!in_grid && c->amb_on && ambient_face(F, cc, x, y, dx, dy, c_open, h, area)) return;
    if (c_open && is_sink(c, cc)) {
        if (in_grid && c->open[j] && !is_sink(c, j) && G->total[j] > 0)
            riemann(F, j, -1, (float)(-dx), (float)dy, h, area, nx, ny, -dx, -dy);
        return;
    }
    int edge = !in_grid || (c->open[j] && is_sink(c, j));
    if (edge) j = -1;
    int j_open = !edge && c->open[j];
    if (!c_open && !j_open) return;
    if (!c_open && edge) return;
    float mc = c_open ? G->total[cc] : 0, mj = j_open ? G->total[j] : 0;
    if (mc <= 0 && mj <= 0) return;
    float nwx = (float)dx, nwy = (float)(-dy);
    if (c_open && (edge || j_open)) riemann(F, cc, edge ? -1 : j, nwx, nwy, h, area, x, y, dx, dy);
    else {
        int g = c_open ? cc : j;
        float sx = c_open ? nwx : -nwx, sy = c_open ? nwy : -nwy;
        wall_flux(F, g, sx, sy, h, area);
    }
    if (j_open && !c->active[c->tile_idx[j]]) sleeping_face_balance(F, j, -nwx, -nwy, h * area);
}

static int tile_has_body(const ss_gas_face_ctx *c, int x0, int y0, int x1, int y1)
{
    int ax = x0 > 0 ? x0 - 1 : 0, ay = y0 > 0 ? y0 - 1 : 0;
    int bx = x1 < c->w ? x1 + 1 : c->w, by = y1 < c->h ? y1 + 1 : c->h;
    for (int y = ay; y < by; y++)
        for (int x = ax; x < bx; x++)
            if (c->body_at[y * c->w + x] != 0) return 1;
    return 0;
}

static void faces_tile(const ss_gas_face_ctx *c, int t, float h, float area, double *acc, uint8_t *skipped)
{
    int tx = t % c->tiles_x, ty = t / c->tiles_x;
    int x0 = tx * c->tile_size, y0 = ty * c->tile_size;
    int x1 = x0 + c->tile_size < c->w ? x0 + c->tile_size : c->w;
    int y1 = y0 + c->tile_size < c->h ? y0 + c->tile_size : c->h;
    if (tile_has_body(c, x0, y0, x1, y1)) { *skipped = 1; return; }
    *skipped = 0;
    int lvl = c->tile_level[t] < c->lts_cycle ? c->tile_level[t] : c->lts_cycle;
    float ht = h * (float)(1 << (c->lts_cycle - lvl));
    fctx F = { c, acc };
    for (int y = y0; y < y1; y++)
        for (int x = x0; x < x1; x++) {
            int cc = y * c->w + x;
            if (x < x1 - 1 || x == c->w - 1 || face_mine(c, t, tile_of(c, x + 1, y), 1)) face(&F, cc, x, y, 1, 0, ht, area);
            if (y < y1 - 1 || y == c->h - 1 || face_mine(c, t, tile_of(c, x, y + 1), 1)) face(&F, cc, x, y, 0, 1, ht, area);
            if (x == x0 && (x == 0 || face_mine(c, t, tile_of(c, x - 1, y), 0))) face(&F, cc, x, y, -1, 0, ht, area);
            if (y == y0 && (y == 0 || face_mine(c, t, tile_of(c, x, y - 1), 0))) face(&F, cc, x, y, 0, -1, ht, area);
        }
}

int ss_gas_faces(const ss_gas_face_ctx *c, const int32_t *tiles, int32_t ntiles, float h, double *acc,
                 uint8_t *skipped, int32_t threads)
{
    if (!c || (!tiles && ntiles > 0) || !acc || !skipped) return -1;
    const float area = c->cell * c->depth;
    int nt = cs_threads(threads);
    if (ntiles < 8) nt = 1;
    if (nt == 1) { /* no parallel region: the caller's workers call this per tile */
        for (int q = 0; q < ntiles; q++) faces_tile(c, tiles[q], h, area, acc + 8 * (size_t)q, skipped + q);
        return 0;
    }
#pragma omp parallel for num_threads(nt) schedule(dynamic, 4)
    for (int q = 0; q < ntiles; q++) faces_tile(c, tiles[q], h, area, acc + 8 * (size_t)q, skipped + q);
    return 0;
}
