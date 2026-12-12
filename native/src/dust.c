/*
 * Dust settling (Simulation.Dust.cs, DustSettleCs) in C: for each listed cell holding dust of one species slot, move a
 * fraction of the dust toward gravity into the open neighbour (x and y components), or into the cell's settled-dust
 * bed when the neighbour is condensed matter and the gas is not blowing up faster than the dust falls. Mass, momentum
 * and energy move with the dust; the potential energy it loses heats the cell it falls into. Deltas are gathered per
 * cell and applied after the loop. Serial, in list order, same operations and order as the C# code (bit-identical).
 */
#include <stddef.h>
#include "common.h"

SS_INLINE void dust_apply(float *rs, const ss_gas *g, const ss_dust_args *a, int i)
{
    float dm = a->dm[i], dpx = a->dpx[i], dpy = a->dpy[i], de = a->de[i];
    if (dm == 0 && dpx == 0 && dpy == 0 && de == 0) return;
    float r = rs[i] + dm;
    rs[i] = r > 0 ? r : 0;
    float tot = 0; /* the total stays the exact species sum */
    for (int q = 0; q < g->ns; q++) tot += g->rho[q][i];
    g->total[i] = tot;
    g->mx[i] += dpx; g->my[i] += dpy; g->en[i] += de;
    a->dm[i] = 0; a->dpx[i] = 0; a->dpy[i] = 0; a->de[i] = 0;
}

int ss_dust_settle(const ss_gas *g, const ss_dust_args *a)
{
    if (!g || !a || a->slot < 0 || a->slot >= g->ns) return -1;
    float *rs = g->rho[a->slot];
    int ns = g->ns;
    float wake_rel = a->wake_rel;
    float cv_s = g->sp_cv[a->slot], h0_s = g->sp_h0[a->slot];
    for (int k = 0; k < a->n; k++) {
        int c = a->cell[k];
        float m = rs[c];
        if (m <= 0) continue;
        float tot = g->total[c];
        float u = g->mx[c] / tot, v = g->my[c] / tot;
        float cv = 0, h0 = 0;
        for (int q = 0; q < ns; q++) {
            float ms = g->rho[q][c];
            if (ms <= 0) continue;
            cv += ms * g->sp_cv[q]; h0 += ms * g->sp_h0[q];
        }
        float ke2 = 0.5f * (u * u + v * v);
        float ein = g->en[c] - tot * ke2 - h0;
        float t = cv > 0 ? cs_maxf(0.0f, ein / cv) : 0.0f;
        float e1 = h0_s + cv_s * t + ke2;
        float vg = u * a->gux[k] + v * a->guy[k];
        int ax = a->mode[k] & 3, ay = (a->mode[k] >> 2) & 3;
        int down = vg + a->w[k] > 0;
        if (ax == 2 && !down) ax = 0;
        if (ay == 2 && !down) ay = 0;
        float qx = ax != 0 ? a->fx[k] * m : 0.0f, qy = ay != 0 ? a->fy[k] * m : 0.0f;
        float qq = qx + qy;
        if (!(qq > 0)) continue;
        a->dm[c] -= qq; a->dpx[c] -= qq * u; a->dpy[c] -= qq * v; a->de[c] -= qq * e1;
        if (ax == 1) { int j = a->tx[k]; a->dm[j] += qx; a->dpx[j] += qx * u; a->dpy[j] += qx * v; a->de[j] += qx * e1 + qx * a->phx[k]; }
        else if (ax == 2) { a->dep_m[k] += qx; a->dep_e[k] += qx * e1; a->dep_px[k] += qx * u; a->dep_py[k] += qx * v; }
        if (ay == 1) { int j = a->ty[k]; a->dm[j] += qy; a->dpx[j] += qy * u; a->dpy[j] += qy * v; a->de[j] += qy * e1 + qy * a->phy[k]; }
        else if (ay == 2) { a->dep_m[k] += qy; a->dep_e[k] += qy * e1; a->dep_px[k] += qy * u; a->dep_py[k] += qy * v; }
        if (qq > wake_rel * tot) a->wake[k] = 1;
    }
    for (int k = 0; k < a->n; k++) {
        dust_apply(rs, g, a, a->cell[k]);
        if (a->tx[k] >= 0) dust_apply(rs, g, a, a->tx[k]);
        if (a->ty[k] >= 0) dust_apply(rs, g, a, a->ty[k]);
    }
    return 0;
}
