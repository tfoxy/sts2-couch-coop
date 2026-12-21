#include <stddef.h>
// Predictor v1. The installed shell validates every snapshot and command.
#include <stdint.h>

typedef uint32_t U;
typedef struct { float a, b, c, d, x, y; } Pose;
typedef struct { float x, y, w, h; } Rect;
typedef struct {
    U version, view, layout, call, sequence, frame, now, width, height, ops;
    U objects, events, replies, pictures, reserved[2];
} Header;
typedef struct {
    U id, generation, parent, root, group, order, flags, bits;
    Rect bounds;
    Pose host, drawn;
    float focus[2], lift[2];
} Object;
typedef struct {
    U gesture, pointer, kind, request, id, generation, ms;
    float x, y, game_x, game_y;
    U flags;
} Event;
typedef struct { U gesture, request, kind, outcome, frame, ms; } Reply;
typedef struct { U sequence, frame, id, generation, parent, bits; } Picture;
typedef struct { U id, generation, ops, palette; Pose pose; } Command;
typedef struct {
    U version, view, layout, call, sequence, frame, count, redraw;
    Command commands[64];
} Output;

_Static_assert(sizeof(Header) == 64 && sizeof(Object) == 112 && sizeof(Event) == 48 &&
               sizeof(Reply) == 24 && sizeof(Picture) == 24 && sizeof(Command) == 40 &&
               sizeof(Output) == 2592, "predictor v1 layout");

enum { SINGLE = 1, FAN = 2, ROOT = 4, ARROW = 8, RETICLE = 32 };
enum { DOWN = 1, PRESS = 3, START = 4, SAMPLE = 5, RELEASE = 6, CANCEL = 7 };
enum { TRANSFORM = 1, RAISE = 2, REDRAW = 16 };
