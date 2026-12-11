/* Shared helpers: .NET-exact min/max, material functions written in the C# evaluation order. */
#ifndef SS_COMMON_H
#define SS_COMMON_H

#include <math.h>
#include <stdint.h>
#include "sandsim_c.h"

#ifdef _OPENMP
#include <omp.h>
#endif

#define SS_INLINE static inline __attribute__((always_inline))

/* System.Math.Max(float, float): NaN if either is NaN; +0 over -0. */
SS_INLINE float cs_maxf(float a, float b)
{
    if (a != a) return a;
    if (b != b) return b;
    if (a == b) return signbit(a) ? b : a;
    return a > b ? a : b;
}

/* System.Math.Min(float, float): NaN if either is NaN; -0 under +0. */
SS_INLINE float cs_minf(float a, float b)
{
    if (a != a) return a;
    if (b != b) return b;
    if (a == b) return signbit(a) ? a : b;
    return a < b ? a : b;
}

SS_INLINE int cs_threads(int requested)
{
#ifdef _OPENMP
    return requested > 1 ? requested : 1;
#else
    (void)requested;
    return 1;
#endif
}

/* MaterialDef.TemperatureFromE */
SS_INLINE float mat_temperature_from_e(const ss_mats *m, int id, float e)
{
    if (e < m->e_melt_start[id]) return cs_maxf(0, e / m->cp_solid[id]);
    if (e < m->e_melt_end[id]) return m->melt_k[id];
    if (e < m->e_boil_start[id]) return m->melt_k[id] + (e - m->e_melt_end[id]) / m->cp_liquid[id];
    if (e < m->e_boil_end[id]) return m->boil_k[id];
    return m->boil_k[id] + (e - m->e_boil_end[id]) / m->cv_gas[id];
}

/* MaterialDef.LiquidFraction */
SS_INLINE float mat_liquid_fraction(const ss_mats *m, int id, float e)
{
    if (e <= m->e_melt_start[id]) return 0;
    if (e >= m->e_melt_end[id]) return 1;
    return m->latent_fusion[id] > 0 ? (e - m->e_melt_start[id]) / m->latent_fusion[id] : 1;
}

/* Simulation.Thermal HeatCapacity(i) for specific energy e */
SS_INLINE float mat_heat_capacity(const ss_mats *m, int id, float e)
{
    if (e < m->e_melt_start[id]) return m->cp_solid[id];
    if (e < m->e_melt_end[id]) return cs_maxf(m->cp_solid[id], m->latent_fusion[id] / 10);
    return m->cp_liquid[id];
}

SS_INLINE int tile_free(const ss_world *w, int i) { return w->tile_owner[w->tile_idx[i]] == 0; }

/* Simulation.GasWakeCell: the 3x3 tiles around cell i become active. */
SS_INLINE void gas_wake_cell(const ss_world *w, ss_gas_tiles *t, int i)
{
    int x = i % w->w, y = i / w->w;
    int tx = x / w->tile_size, ty = y / w->tile_size;
    for (int dy = -1; dy <= 1; dy++)
        for (int dx = -1; dx <= 1; dx++) {
            int ax = tx + dx, ay = ty + dy;
            if (ax < 0 || ay < 0 || ax >= w->tiles_x || ay >= w->tiles_y) continue;
            int k = ay * w->tiles_x + ax;
            t->active[k] = 1;
            t->quiet[k] = 0;
        }
}

/* Simulation.GasTemperature(j) (NaN without gas). */
SS_INLINE float gas_temperature(const ss_gas *g, int j)
{
    float tot = g->total[j];
    if (tot <= 0) return NAN;
    float ke = 0.5f * (g->mx[j] * g->mx[j] + g->my[j] * g->my[j]) / tot;
    float ein = g->en[j] - ke;
    float h0 = 0, cv = 0;
    for (int s = 0; s < g->ns; s++) {
        float ms = g->rho[s][j];
        if (ms <= 0) continue;
        h0 += ms * g->sp_h0[s];
        cv += ms * g->sp_cv[s];
    }
    return cv > 0 ? cs_maxf(0, (ein - h0) / cv) : NAN;
}

/* Simulation.GasPressure(j) */
SS_INLINE float gas_pressure(const ss_gas *g, int j, float cell_volume)
{
    float tot = g->total[j];
    if (tot <= 0) return 0;
    float t = gas_temperature(g, j);
    float mr = 0;
    for (int s = 0; s < g->ns; s++) {
        float ms = g->rho[s][j];
        if (ms > 0) mr += ms * g->sp_r[s];
    }
    return mr * t / cell_volume;
}

/* Simulation.Thermal GasHeatCapacity(j) */
SS_INLINE float gas_heat_capacity(const ss_gas *g, int j)
{
    float c = 0;
    for (int s = 0; s < g->ns; s++) {
        float m = g->rho[s][j];
        if (m > 0) c += m * g->sp_cv[s];
    }
    return cs_maxf(c, 1e-30f);
}

#endif
