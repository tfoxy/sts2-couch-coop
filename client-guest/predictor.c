// Hand and targeting prediction only. Input ownership stays with the shell.
#include "fan.h"

typedef struct { U request, kind, after, failed; } Ack;
enum Phase { IDLE, PRESSED, FOLLOW, HOLD, AIM, RESUME, RETURN, HOST };
static struct {
    U view, layout, gesture, id, generation;
    enum Phase phase;
    U released, painted, arrow, over, regrab, line_frame, release_frame, late_target;
    U mouse, dropped, relift;
    float lift;
    U at, last_ms, sequence;
    float x, y, press_y, blend;
    Pose last, from, host, offset;
    Ack press, drag, line, boundary, release;
    Picture history[64];
    U count, head;
} hand;
// A reply can precede the draw on which the guest classifies its sample.
// Store sparse request IDs, not direct-mapped slots that alias every 64 sends.
static Reply early[64];
static U early_count, newest_request;
// What a gesture has done to its lift. A new layout rebuilds the hand while the finger goes on,
// so this lasts until the view or the gesture differs.
static struct { U view, gesture, entered, no_lift; } kept;

static int inside(Rect r, float x, float y) {
    return x >= r.x && x <= r.x+r.w && y >= r.y && y <= r.y+r.h;
}

static void resolve(Ack *ack, const Reply *r) {
    if (!ack->request || r->request != ack->request || r->kind != ack->kind ||
        r->gesture != hand.gesture || ack->after || ack->failed) return;
    if (r->outcome != 1) ack->failed = 1;
    else if (r->frame != UINT32_MAX) ack->after = r->frame + 1;
}

static int arrowed(U bits) { return (bits & (ROOT | ARROW)) == (ROOT | ARROW); }

static Ack marked(const Event *e) {
    Ack a = {e->request, e->kind, 0, 0};
    for (U i = 0; i < early_count; ++i) {
        if (early[i].request != e->request) continue;
        resolve(&a, &early[i]);
        break;
    }
    return a;
}

static int reached(Ack a, U frame) { return a.after && frame >= a.after; }

static void resume(U now) {
    hand.phase = RESUME;
    hand.from = hand.last;
    hand.last_ms = now;
    hand.blend = 0;
}

static void return_card(U now) {
    if (hand.phase != RETURN) hand.last_ms = now;
    hand.phase = RETURN;
    return_fan(now);
}

static void aim(U now, Pose pose) {
    hand.phase = AIM;
    hand.at = now;
    hand.from = pose;
    hand.late_target = 0;
}

static void observe(const Picture *p, U now) {
    if (hand.phase == IDLE || hand.phase == RETURN || hand.phase == HOST || hand.phase == PRESSED) return;
    int arrow = (p->bits & ARROW) && (p->bits & ROOT);
    if (arrow) hand.arrow = kept.no_lift = 1;
    if ((p->bits & FAN) && (reached(hand.drag, p->frame) || reached(hand.release, p->frame))) {
        return_card(now);
    } else if (p->bits & ROOT) {
        if (arrow) {
            if (hand.late_target) aim(now, hand.last);
            else if (hand.phase != AIM) return_card(now);
        } else if (hand.released && reached(hand.release, p->frame) && hand.phase != AIM) {
            return_card(now);
        } else if (hand.phase == AIM && !hand.arrow) {
            // Local draws and repeated submissions of the same host frame
            // cannot settle a refusal. A play-line reply survives reticle edges.
            if (hand.released && reached(hand.release, p->frame)) {
                if (!hand.release_frame) hand.release_frame = p->frame;
                else if (p->frame > hand.release_frame) {
                    hand.late_target = 1;
                    return_card(now);
                }
            } else if (!hand.released && reached(hand.line, p->frame)) {
                if (!hand.line_frame) hand.line_frame = p->frame;
                else if (p->frame > hand.line_frame) resume(now);
            }
        }
    }
}

// The hand row's own lift, as SessionHandCapture writes it. A client that does not follow the
// host's gestures passes it on unchanged. It is no drag lift: that card stays at the finger.
#define ROW_LIFT (-119.0f)
static float row_lift(const Object *o) { return o->lift[1] == ROW_LIFT ? 0 : o->lift[1]; }

// How the host shows a card that follows a touch: lifted by the client's drag lift (negative
// is up) until the play line is first crossed, and from then on only above it. A re-grab and a
// seen arrow end the lift for the rest of the gesture.
static float drag_lift(void) {
    return hand.mouse || kept.no_lift || hand.dropped ? 0 : hand.lift;
}

static Pose finger(void) {
    Pose pose = hand.offset;
    pose.x += hand.x;
    pose.y += hand.y + drag_lift();
    return pose;
}

static float play_line(void) {
    return hand.press_y > 810 ? maxf(810, hand.press_y-100) : minf(810, hand.press_y-50);
}

static void begin(const Event *e, const Object *o) {
    int regrab = hand.released && hand.id == e->id && hand.generation == e->generation &&
                 (o->bits & ROOT) && !hand.arrow;
    Pose base = regrab && hand.painted ? hand.last : o->host;
    hand.id = e->id;
    hand.generation = e->generation;
    hand.gesture = e->gesture;
    hand.regrab = regrab;
    hand.phase = PRESSED;
    hand.x = e->x;
    hand.y = e->y;
    // The down event carries the transport position, quantized to .01 px.
    hand.press_y = (float)(__builtin_floor((double)e->game_y * 100 + 0.5) / 100);
    hand.last = base;
    hand.host = o->host;
    hand.offset = (Pose){1,0,0,1,0,0};
    if (regrab) {
        hand.offset = base;
        hand.offset.x -= e->x;
        hand.offset.y -= e->y;
    }
    hand.press = hand.drag = hand.line = hand.boundary = hand.release = (Ack){0};
    hand.count = hand.head = hand.sequence = 0;
    hand.released = hand.painted = hand.arrow = hand.over = hand.late_target = 0;
    hand.release_frame = hand.line_frame = 0;
    hand.mouse = e->flags & 1;
    hand.lift = row_lift(o);
    hand.dropped = hand.relift = 0;
    if (kept.view != hand.view || kept.gesture != e->gesture) {
        kept.view = hand.view;
        kept.gesture = e->gesture;
        kept.entered = kept.no_lift = 0;
    }
    if (regrab) kept.no_lift = 1;
    // A dragging down (flag 8) restarts a drag in a new layout. Its point may be all
    // that is left of a crossing.
    if (e->kind == DOWN && (e->flags & 8) && e->y < play_line()) kept.entered = 1;
    fan.count = 0;
}

static void move(const Header *h, const Object *objects, const Object *o, const Event *e) {
    if (e->kind == START) {
        hand.phase = FOLLOW;
        hand.drag = marked(e);
        start_fan(h, objects, o);
    }
    // Motion in the browser follows the drawn point, even over a locally moved card.
    U over = e->y < play_line();
    float lifted = drag_lift();
    kept.entered |= over;
    if (arrowed(o->bits)) kept.no_lift = 1;
    hand.dropped = kept.entered && !over;
    int play = !(o->bits & ARROW) && !hand.arrow && over != hand.over;
    // A new lift waits for the host like a crossing, so the picture does not jump.
    // Before the first draw there is no picture of ours to keep.
    int crossing = play || hand.relift || (hand.painted && drag_lift() != lifted);
    hand.relift = 0;
    for (U i = 0; i < h->objects && !crossing; ++i) {
        if (objects[i].bits & RETICLE) {
            Rect r = objects[i].bounds;
            crossing = inside(r, hand.x, hand.y) != inside(r, e->x, e->y);
        }
    }
    hand.x = e->x;
    hand.y = e->y;
    if (!crossing) return;
    Ack edge = marked(e);
    if (play) {
        hand.over = over;
        hand.line_frame = 0;
        hand.line = over ? edge : (Ack){0};
        if (over && (o->bits & SINGLE)) {
            aim(e->ms, hand.painted || hand.regrab ? hand.last : finger());
        } else if (!over && hand.phase == AIM) {
            resume(e->ms);
            return;
        }
    }
    if (hand.phase != AIM) {
        if (!hand.painted && !hand.regrab) hand.last = finger();
        hand.boundary = edge;
        hand.phase = HOLD;
    }
}

static void draw(const Header *h, const Object *o, Output *out) {
    if (hand.phase == IDLE || hand.phase == PRESSED || hand.phase == HOST) return;
    if (hand.phase == AIM) {
        Pose target = {0.75f,0,0,0.75f,h->width*0.5f,h->height-158.25f};
        Pose next = mix(hand.from, target, approach(delta(h->now, hand.at)));
        if (hand.arrow && ((hand.painted && close_pose(o->host, hand.last)) || close_pose(o->host, next) ||
                           (close_pose(o->host, target) && close_pose(next, target)))) {
            hand.phase = HOST;
            return;
        }
        hand.last = next;
        out->redraw = 1;
    } else if (hand.phase == RETURN) {
        U elapsed = delta(h->now, hand.last_ms);
        if (elapsed) {
            float gap = distance(hand.last, o->host, o->bounds);
            float host = distance(hand.host, o->host, o->bounds) * minf(1, 33.0f/elapsed);
            float cap = host > 30 ? host+30 : 30;
            if (gap <= cap) { hand.phase = HOST; return; }
            hand.last = mix(hand.last, o->host, cap/gap);
        }
        hand.last_ms = h->now;
        out->redraw = 1;
    } else if (!hand.released) {
        if (hand.phase == HOLD && (hand.boundary.failed || reached(hand.boundary, h->frame))) resume(h->now);
        if (hand.phase == RESUME) {
            hand.blend += blend_step(h->now, hand.last_ms);
            hand.last_ms = h->now;
            hand.last = mix(hand.from, finger(), minf(1, hand.blend/60));
            if (hand.blend >= 60) hand.phase = FOLLOW;
            else out->redraw = 1;
        }
        if (hand.phase == FOLLOW) hand.last = finger();
    }
    hand.host = o->host;
    hand.painted = 1;
    emit(out, o, hand.last, !hand.arrow);
}

static const Object *find(const Object *objects, U n, U id, U generation) {
    for (U i = 0; i < n; ++i) {
        const Object *o = &objects[i];
        if (o->id == id && o->generation == generation && !(o->bits & RETICLE) && (o->flags & 1)) return o;
    }
    return NULL;
}

int step(U size) {
    const Header *h = (const Header *)(uintptr_t)0;
    Output *out = (Output *)(uintptr_t)32768;
    if (size < 64 || h->version != 1 || h->objects > 64 || h->events > 64 ||
        h->replies > 64 || h->pictures > 64 ||
        size != 64 + 112*h->objects + 48*h->events + 24*h->replies + 24*h->pictures) return -1;
    const Object *objects = (const Object *)(h+1);
    const Event *events = (const Event *)(objects+h->objects);
    const Reply *results = (const Reply *)(events+h->events);
    const Picture *pictures = (const Picture *)(results+h->replies);
    out->version = 1; out->view = h->view; out->layout = h->layout; out->call = h->call;
    out->sequence = h->sequence; out->frame = h->frame; out->count = out->redraw = 0;
    if (h->view != hand.view || h->layout != hand.layout) {
        hand.view = h->view;
        hand.layout = h->layout;
        hand.id = hand.gesture = fan.count = hand.released = 0;
        hand.phase = IDLE;
        early_count = newest_request = 0;
    }
    const Object *held = find(objects, h->objects, hand.id, hand.generation);
    if (!held) {
        hand.phase = IDLE;
        hand.released = fan.count = 0;
    }
    if (held && hand.phase != IDLE) {
        float lifted = drag_lift();
        hand.lift = row_lift(held);
        // The row can show an arrow that no applied picture has reported.
        if (hand.phase != PRESSED && arrowed(held->bits)) kept.no_lift = 1;
        hand.relift = hand.painted && drag_lift() != lifted;
    }
    for (U i = 0; i < h->events; ++i) {
        const Event *e = &events[i];
        if (e->request > newest_request) newest_request = e->request;
        if (e->kind == DOWN || (e->kind == PRESS && hand.gesture != e->gesture)) {
            held = find(objects, h->objects, e->id, e->generation);
            if (!held) { hand.phase = IDLE; fan.count = 0; continue; }
            begin(e, held);
        }
        if (!held || hand.gesture != e->gesture || hand.phase == IDLE) continue;
        if (e->kind == CANCEL) { hand.phase = IDLE; hand.released = fan.count = 0; continue; }
        if (e->id != hand.id || e->generation != hand.generation || hand.released) continue;
        if (e->kind == PRESS) hand.press = marked(e);
        if ((e->kind == START && hand.phase == PRESSED) ||
            (e->kind == SAMPLE && hand.phase != PRESSED && hand.phase != RETURN && hand.phase != HOST))
            move(h, objects, held, e);
        if (e->kind == RELEASE) {
            if (hand.phase == PRESSED) hand.phase = IDLE;
            else {
                // A later crossing result must not resume a released drag.
                // The drag and release still own their independent watermarks.
                hand.line = hand.boundary = (Ack){0};
                hand.release = marked(e);
                hand.released = 1;
                if (!hand.painted && hand.phase != AIM && hand.phase != HOLD) hand.last = finger();
            }
        }
    }
    // No move came with the new lift, so there is no reply to wait for: blend to it now.
    if (hand.relift && !hand.released && (hand.phase == FOLLOW || hand.phase == RESUME)) resume(h->now);
    hand.relift = 0;
    // The transport assigns increasing IDs to the ordered input samples.
    for (U i = 0; i < early_count;) {
        if (early[i].request <= newest_request) early[i] = early[--early_count];
        else ++i;
    }
    for (U i = 0; i < h->replies; ++i) {
        const Reply *r = &results[i];
        if (r->request > newest_request) {
            if (early_count == 64) return -1;
            early[early_count++] = *r;
        }
        resolve(&hand.press, r); resolve(&hand.drag, r); resolve(&hand.line, r);
        resolve(&hand.boundary, r); resolve(&hand.release, r);
    }
    if (!held || hand.phase == IDLE) return 32;
    if (hand.phase == PRESSED && hand.press.failed) { hand.phase = IDLE; return 32; }
    // A refused motion does not end the gesture. Only the fan and a
    // boundary hold depend on it. Active aiming still waits for pictures.
    if (hand.phase != HOST && (hand.release.failed || hand.press.failed)) return_card(h->now);
    if (hand.drag.failed || reached(hand.drag, h->frame)) return_fan(h->now);
    for (U i = 0; i < h->pictures; ++i) {
        const Picture *p = &pictures[i];
        if (p->id != hand.id || p->generation != hand.generation || (hand.count && p->sequence <= hand.sequence)) continue;
        hand.sequence = p->sequence;
        hand.history[hand.head] = *p;
        hand.head = (hand.head + 1) % 64;
        if (hand.count < 64) ++hand.count;
        if (hand.late_target && (p->bits & (ROOT | ARROW)) == (ROOT | ARROW)) aim(h->now, hand.last);
        observe(p, h->now);
    }
    if (h->replies) {
        for (U i = 0; i < hand.count; ++i)
            observe(&hand.history[(hand.head + 64 - hand.count + i) % 64], h->now);
    }
    draw(h, held, out);
    draw_fan(h, objects, out);
    if (!(h->ops & REDRAW)) out->redraw = 0;
    return 32 + out->count * 40;
}
