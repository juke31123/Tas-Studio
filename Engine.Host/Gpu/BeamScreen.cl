typedef struct {
    float x, y, vx, vy;
    float targetX, targetY, radius, phase, scale;
    int frames, flags, airJumps, dashes, dashTicks, previous;
} Anchor;

typedef struct {
    float frameDelta, runSpeed, acceleration, jump, airJump, gravity, maxFall, dashSpeed;
    int dashTicks, abilities, omniDash;
    uint seed;
} Settings;

typedef struct {
    float score;
    int first, second, third, firstLength, secondLength, thirdLength;
} Trial;

uint next_random(uint *state)
{
    uint x = *state;
    x ^= x << 13;
    x ^= x >> 17;
    x ^= x << 5;
    *state = x;
    return x;
}

int make_input(uint *seed, int allowed, int direction, int bias)
{
    uint roll = next_random(seed);
    int x = bias ? direction : (int)(roll % 3) - 1;
    int y = (roll & 32) ? 0 : (int)((roll >> 6) % 3) - 1;
    return (x + 1) + (y + 1) * 3 + 9 * ((int)(roll >> 12) & allowed);
}

__kernel void screen_beam(__global const Anchor *anchors, __global Trial *trials, Settings settings)
{
    size_t index = get_global_id(0);
    Anchor a = anchors[index / 512];
    uint random = (uint)(index + 1) * 747796405u ^ settings.seed;
    if (!random) random = 1;
    int direction = a.targetX >= a.x ? 1 : -1;
    int mask = ((settings.abilities & 1) ? 1 : 0) | ((settings.abilities & 4) ? 2 : 0);
    int first = make_input(&random, mask, direction, (index & 3) != 0);
    int second = make_input(&random, mask, direction, (index & 1) != 0);
    int third = make_input(&random, mask, direction, (index & 7) != 0);
    int firstLength = min(a.frames, 1 + (int)(next_random(&random) % max(1, a.frames / 2)));
    int secondLength = min(a.frames - firstLength, 1 + (int)(next_random(&random) % max(1, a.frames / 2)));
    int thirdLength = min(a.frames - firstLength - secondLength, (int)(next_random(&random) % (a.frames + 1)));
    int framesToTry = firstLength + secondLength + thirdLength;

    float x = a.x, y = a.y, vx = a.vx, vy = a.vy;
    float phase = a.phase;
    int grounded = (a.flags & 1) != 0;
    int wall = (a.flags & 2) != 0;
    int facing = (a.flags & 4) ? 1 : -1;
    int jump = (a.flags & 8) != 0, dash = (a.flags & 16) != 0;
    int airJumps = a.airJumps, dashes = a.dashes, dashTicks = a.dashTicks;
    int previous = a.previous;
    float best = INFINITY, remaining = INFINITY;
    for (int frame = 0; frame < framesToTry; ++frame)
    {
        int row = frame < firstLength ? first : frame < firstLength + secondLength ? second : third;
        phase += settings.frameDelta * a.scale;
        // PUs consume the previous rendered input. CPU replay handles the full
        // contact, timer, buffering and ability rules.
        while (phase >= .02f)
        {
            phase -= .02f;
            int moveX = previous % 3 - 1, moveY = previous / 3 % 3 - 1;
            if (dash && dashes > 0 && dashTicks <= 0)
            {
                float2 aim = (float2)(moveX, moveY);
                if (!settings.omniDash || all(aim == 0)) aim = (float2)(facing, 0);
                if (settings.omniDash == 2 && (moveY > 0 || (moveY < 0 && !grounded)))
                {
                    trials[index].score = INFINITY;
                    return;
                }
                aim = normalize(aim) * settings.dashSpeed;
                vx = aim.x; vy = aim.y;
                dashTicks = settings.dashTicks;
                --dashes;
            }
            dash = 0;
            if (dashTicks > 0) --dashTicks;
            else
            {
                vx += clamp(moveX * settings.runSpeed - vx, -settings.acceleration, settings.acceleration);
                vy = grounded ? 0 : fmax(-settings.maxFall, vy - settings.gravity);
                if (jump && (grounded || (wall && (settings.abilities & 8)) || (airJumps > 0 && (settings.abilities & 2))))
                {
                    if (grounded || wall) vy = settings.jump;
                    else { vy = settings.airJump; --airJumps; }
                    if (!grounded && wall) vx = -facing * settings.runSpeed;
                    grounded = 0;
                }
            }
            jump = 0;
            wall = 0;
            if (moveX) facing = moveX;
            x += vx * .02f;
            y += vy * .02f;
            if ((a.flags & 1) && y < a.y) { y = a.y; vy = 0; grounded = 1; }
        }
        int pressed = (row / 9) & ~(previous / 9);
        jump |= pressed & 1;
        dash |= (pressed & 2) != 0;
        previous = row;
        remaining = fmax(0.0f, length((float2)(a.targetX - x, a.targetY - y)) - a.radius);
        best = fmin(best, remaining + frame * .25f);
    }
    Trial result = {best + remaining * .25f, first, second, third, firstLength, secondLength, thirdLength};
    trials[index] = result;
}
