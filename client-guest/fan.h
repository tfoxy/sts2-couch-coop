#include "pose.h"

// Reflow belongs to a pickup, not to a slot. Never reuse an old generation.
typedef struct {
    U id, generation;
    Pose from, last, host;
    float shift;
} Neighbor;
static struct {
    U count, painted, returning, last_ms;
    float elapsed;
    Neighbor rows[64];
} fan;

static void emit(Output *out, const Object *o, Pose pose, int raise) {
    Command *c = &out->commands[out->count++];
    *c = (Command){o->id, o->generation, TRANSFORM | (raise ? RAISE : 0), 0, pose};
}

static void start_fan(const Header *h, const Object *objects, const Object *held) {
    const Object *slots[64];
    U count = 0;
    fan.count = fan.returning = fan.painted = 0;
    fan.elapsed = 0;
    if (!(held->bits & FAN)) return;
    for (U i = 0; i < h->objects; ++i) {
        const Object *o = &objects[i];
        if (!(o->flags & 1) || !(o->bits & FAN) || (o->bits & RETICLE) || o->group != held->group) continue;
        U j = count++;
        while (j && slots[j-1]->host.x > o->host.x) { slots[j] = slots[j-1]; --j; }
        slots[j] = o;
    }
    U gap = 0;
    while (gap < count && slots[gap] != held) ++gap;
    if (gap == count) return;
    for (U i = 0; i < count; ++i) {
        if (i == gap) continue;
        const Object *o = slots[i], *next = slots[i < gap ? i + 1 : i - 1];
        float shift = (next->host.x - o->host.x) * 0.5f;
        if (shift != 0) fan.rows[fan.count++] = (Neighbor){o->id, o->generation, o->host, o->host, o->host, shift};
    }
}

static void return_fan(U now) {
    if (!fan.painted) fan.count = 0;
    if (!fan.returning) { fan.returning = 1; fan.last_ms = now; }
}

static void draw_fan(const Header *h, const Object *objects, Output *out) {
    if (!fan.count) return;
    float step = fan.painted ? blend_step(h->now, fan.last_ms) : 0;
    fan.painted = 1;
    fan.last_ms = h->now;
    const Object *current[64];
    float limit = 1;
    for (U i = 0; i < fan.count;) {
        Neighbor *n = &fan.rows[i];
        const Object *o = NULL;
        for (U j = 0; j < h->objects; ++j) {
            if (objects[j].id == n->id && objects[j].generation == n->generation) o = &objects[j];
        }
        if (!o || !(o->bits & FAN) || (o->bits & RETICLE) || !(o->flags & 1)) {
            fan.rows[i] = fan.rows[--fan.count];
            continue;
        }
        current[i++] = o;
        if (fan.returning && step > 0) {
            float gap = distance(n->last, o->host, o->bounds);
            float cap = distance(n->host, o->host, o->bounds) + 8;
            if (gap > cap) limit = minf(limit, cap/gap);
            limit = minf(limit, angle_limit(n->last, o->host));
        }
    }
    if (fan.returning && step > 0 && limit == 1) { fan.count = 0; return; }
    fan.elapsed = minf(120, fan.elapsed + step);
    for (U i = 0; i < fan.count; ++i) {
        Neighbor *n = &fan.rows[i];
        n->host = current[i]->host;
        if (fan.returning) n->last = mix(n->last, n->host, minf(limit, step/100));
        else { n->last = n->from; n->last.x += n->shift * (fan.elapsed/120); }
        emit(out, current[i], n->last, 0);
    }
    if (fan.count && (fan.returning || fan.elapsed < 120)) out->redraw = 1;
}
