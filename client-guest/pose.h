#include "abi.h"

static float minf(float a, float b) { return a < b ? a : b; }
static float maxf(float a, float b) { return a > b ? a : b; }
static U delta(U now, U then) { return now < then ? 0 : now - then; }
static float blend_step(U now, U start) { return minf(33, delta(now, start)); }
static float length(float x, float y) { return __builtin_sqrtf(x*x + y*y); }
static Pose mix(Pose a, Pose b, float t) {
    return (Pose){a.a + (b.a-a.a)*t, a.b + (b.b-a.b)*t, a.c + (b.c-a.c)*t,
                  a.d + (b.d-a.d)*t, a.x + (b.x-a.x)*t, a.y + (b.y-a.y)*t};
}

// Range-reduce exp(-elapsed/134) to [0, 1/8], then square back.
// Double intermediates keep the result within one binary32 rounding step.
static float approach(U elapsed) {
    if (elapsed >= 2680) return 1;
    double x = -(double)elapsed / 134, factor = 1;
    while (x < -0.125) { x *= 0.5; factor *= 2; }
    double p = 1 + x*(1 + x*(0.5 + x*(1.0/6 + x*(1.0/24 + x*(1.0/120 +
                     x*(1.0/720 + x*(1.0/5040 + x/40320)))))));
    while (factor > 1) { p *= p; factor *= 0.5; }
    return (float)(1-p);
}

static int close_pose(Pose a, Pose b) {
    return length(a.x-b.x, a.y-b.y) <= 4 && length(a.a-b.a, a.b-b.b) <= 0.01f &&
           length(a.c-b.c, a.d-b.d) <= 0.01f;
}

static float distance(Pose a, Pose b, Rect r) {
    float far = 0;
    for (U i = 0; i < 4; ++i) {
        float x = r.x + ((i & 1) ? r.w : 0), y = r.y + ((i & 2) ? r.h : 0);
        far = maxf(far, length((a.a-b.a)*x + (a.c-b.c)*y + a.x-b.x,
                               (a.b-b.b)*x + (a.d-b.d)*y + a.y-b.y));
    }
    return far;
}

// The interpolated x axis may rotate at most one degree per fan draw.
// Resolve the destination relative to the source with cross/dot products.
static float angle_limit(Pose a, Pose b) {
    float cross = __builtin_fabsf(a.a*b.b - a.b*b.a);
    float dot = a.a*b.a + a.b*b.b;
    float excess = cross * 0.999847695f - dot * 0.017452406f;
    if (excess <= 0) return 1;
    float from = (a.a*a.a + a.b*a.b) * 0.017452406f;
    return from / (from + excess);
}
