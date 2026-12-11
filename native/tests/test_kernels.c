/* Fast C-only checks of the kernels (no .NET). Physics parity with the C# solver is tested from C#
 * (src/SandSim.Tests/Native), where both paths run on the same scene. */
#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "sandsim_c.h"

static int fails = 0;
#define CHECK(c, ...) do { if (!(c)) { fails++; printf("FAIL %s:%d: ", __FILE__, __LINE__); printf(__VA_ARGS__); printf("\n"); } } while (0)

typedef struct grid {
    int w, h, n;
    int16_t *mat; uint8_t *kind; float *mass, *energy, *peak; int32_t *body, *owner, *tidx;
    float *rho0, *tot, *mx, *my, *en;
    uint8_t *active; int32_t *quiet; uint8_t *sees;
} grid;

static grid make(int w, int h)
{
    grid g = { w, h, w * h };
    int n = g.n;
    g.mat = calloc(n, 2); g.kind = calloc(n, 1); g.mass = calloc(n, 4); g.energy = calloc(n, 4); g.peak = calloc(n, 4);
    g.body = calloc(n, 4); g.owner = calloc(n, 4); g.tidx = calloc(n, 4);
    g.rho0 = calloc(n, 4); g.tot = calloc(n, 4); g.mx = calloc(n, 4); g.my = calloc(n, 4); g.en = calloc(n, 4);
    g.active = calloc(n, 1); g.quiet = calloc(n, 4); g.sees = calloc(n, 1);
    for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) g.tidx[y * w + x] = (y / 4) * ((w + 3) / 4) + x / 4;
    return g;
}

/* material 1: rock-like */
static float cp_s[2] = { 1000, 800 }, cp_l[2] = { 1000, 1000 }, cv[2] = { 700, 700 }, mk[2] = { 1000, 1500 }, bk[2] = { 2000, 2500 };
static float lfu[2] = { 0, 4e5f }, ems[2], eme[2], ebs[2], ebe[2], cond[2] = { 1, 3 }, lcond[2] = { 1, 2 }, pack[2] = { 0.6f, 0.6f }, emi[2] = { 0.5f, 0.9f };
static float lv[2] = { 0, 0 }, mm[2] = { 0.03f, 0.06f };

static ss_mats mats(void)
{
    for (int i = 0; i < 2; i++) {
        ems[i] = cp_s[i] * mk[i]; eme[i] = ems[i] + lfu[i]; ebs[i] = eme[i] + cp_l[i] * (bk[i] - mk[i]); ebe[i] = ebs[i];
    }
    ss_mats m = { 2, cp_s, cp_l, cv, mk, bk, lfu, ems, eme, ebs, ebe, cond, lcond, pack, emi };
    return m;
}

static double run_thermal(grid *g, int threads, int steps, float *lost_out)
{
    ss_world w = { g->w, g->h, g->n, 4, (g->w + 3) / 4, (g->h + 3) / 4, 0.1f, 0.01f, 0.1f * 0.1f * 0.01f,
                   g->mat, g->kind, g->mass, g->energy, g->peak, g->body, g->owner, g->tidx };
    ss_mats m = mats();
    float *rho[1] = { g->rho0 };
    float spcv = 743, spr = 296.8f, sph0 = 0;
    ss_gas gas = { 1, rho, g->tot, g->mx, g->my, g->en, &spcv, &spr, &sph0 };
    ss_gas_tiles tiles = { g->active, g->quiet };
    int n = g->n;
    ss_thermal_scratch s = { calloc(n, 4), calloc(n, 4), calloc(n, 4), calloc(n, 4), calloc(n, 4), calloc(n, 4), calloc(n, 1), calloc(n, 4) };
    ss_thermal_params p = { 0.005f, 10 * 0.1f * 0.01f, 1000, 3, 0, threads };
    int32_t spidx[2] = { -1, -1 };
    double lost = 0;
    for (int k = 0; k < steps; k++) {
        ss_thermal_out o = { 0 };
        CHECK(ss_thermal_prepare(&w, &m, &gas, &p, &s, &o) == 0, "prepare");
        CHECK(ss_thermal_run(&w, &m, &gas, &tiles, g->sees, NULL, lv, mm, spidx, &p, &s, &o) == 0, "run");
        lost += o.lost_energy;
    }
    if (lost_out) *lost_out = (float)lost;
    double e = 0;
    for (int i = 0; i < n; i++) e += g->energy[i] + g->en[i];
    free(s.t); free(s.de); free(s.k); free(s.c); free(s.qe); free(s.qs); free(s.flag); free(s.candidates);
    return e;
}

static void fill(grid *g)
{
    for (int y = 0; y < g->h; y++)
        for (int x = 0; x < g->w; x++) {
            int i = y * g->w + x;
            if (y < g->h / 2) {
                /* gas above */
                g->rho0[i] = g->tot[i] = 1.2e-4f; g->en[i] = 1.2e-4f * 743 * 300;
                continue;
            }
            g->mat[i] = 1; g->kind[i] = SS_SOLID; g->mass[i] = 2700 * 1e-4f;
            float t = x < g->w / 2 ? 900 : 300;
            g->energy[i] = g->mass[i] * 800 * t; g->peak[i] = t;
        }
}

int main(void)
{
    printf("%s, abi %d, max threads %d\n", ss_build_info(), ss_abi_version(), ss_max_threads());
    CHECK(ss_abi_version() == SS_ABI_VERSION, "abi");

    /* 1. Energy: conduction + gas exchange conserve; radiation is booked as lost. */
    grid a = make(64, 32), b = make(64, 32);
    fill(&a); fill(&b);
    double e0 = 0;
    for (int i = 0; i < a.n; i++) e0 += a.energy[i] + a.en[i];
    float lost1 = 0, lost4 = 0;
    double e1 = run_thermal(&a, 1, 20, &lost1);
    CHECK(fabs(e1 + lost1 - e0) < 1e-5 * e0, "energy drift %.3e of %.3e", e1 + lost1 - e0, e0);
    /* heat flowed from the hot half to the cold half */
    int mid = (a.h * 3 / 4) * a.w;
    CHECK(a.energy[mid + a.w / 2 - 1] < b.energy[mid + a.w / 2 - 1], "hot side cooled");
    CHECK(a.energy[mid + a.w / 2] > b.energy[mid + a.w / 2], "cold side warmed");
    /* the gas next to the ground warmed or cooled, so its tiles woke */
    int woke = 0;
    for (int t = 0; t < a.n; t++) woke += a.active[t];
    CHECK(woke > 0, "gas tiles woken");

    /* 2. Determinism across thread counts: bit-identical. */
    double e4 = run_thermal(&b, 4, 20, &lost4);
    CHECK(memcmp(a.energy, b.energy, a.n * 4) == 0 && memcmp(a.en, b.en, a.n * 4) == 0, "1 vs 4 threads differ");
    CHECK(e1 == e4, "totals differ");

    /* 3. Radiation: a lone hot cell seeing space on every face loses energy, booked exactly. */
    grid c = make(8, 8);
    int i = 3 * 8 + 3;
    c.mat[i] = 1; c.kind[i] = SS_SOLID; c.mass[i] = 0.27f; c.energy[i] = 0.27f * 800 * 1200; c.peak[i] = 1200; c.sees[i] = 15;
    double ec0 = c.energy[i];
    float lostc = 0;
    double ec1 = run_thermal(&c, 1, 1, &lostc);
    /* the cell's energy is a float (ulp ~0.03 J here): booked to within two ulps */
    CHECK(ec1 < ec0 && fabs(ec0 - ec1 - lostc) <= 2 * (nextafterf((float)ec0, INFINITY) - (float)ec0), "radiation booked: %.6e vs %.6e", ec0 - ec1, (double)lostc);

    if (fails) { printf("%d check(s) failed\n", fails); return 1; }
    printf("all kernel checks passed\n");
    return 0;
}
