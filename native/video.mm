// The picture, paced by the monitor. Same rules as VideoView.cs of the Windows version, with Metal instead of Direct3D:
// received pictures go into a small queue; once per refresh (CADisplayLink on a thread of its own) the queue advances by source rate /
// refresh rate pictures (exactly 1 when both are equal within 2 %: every picture shown once). The buffer starts at 2 pictures and
// grows by one (up to 6) whenever it runs empty. A picture is dropped only when the queue stayed above the target for a whole 2 s
// window (clock drift), never because of a single burst. Interlaced: two field pictures per frame (bob, top field first).
#import "fvmac.h"
#import <Metal/Metal.h>
#import <QuartzCore/QuartzCore.h>
#include <algorithm>
#include <atomic>
#include <cmath>
#include <deque>
#include <mutex>
#include <vector>

static const char* shaders = R"(
#include <metal_stdlib>
using namespace metal;
struct V { float4 pos [[position]]; float2 uv; };
vertex V vs(uint id [[vertex_id]]) {
    float2 t = float2((id << 1) & 2, id & 2);
    return {float4(t * float2(2, -2) + float2(-1, 1), 0, 1), t};
}
constexpr sampler near(filter::nearest, address::clamp_to_edge), line(filter::linear, address::clamp_to_edge);
// p.xy: size of the picture, p.zw: source pixels per screen pixel
fragment float4 fs(V i [[stage_in]], texture2d<float> tex [[texture(0)]], constant float4& p [[buffer(0)]]) {
    if (all(abs(p.zw - 1) < 1e-4f)) return float4(tex.sample(near, i.uv).rgb, 1);
    if (all(p.zw > 1)) { // smaller: the mean of the source pixels under the screen pixel, so nothing flickers
        int2 n = int2(ceil(p.zw));
        float3 sum = 0;
        for (int y = 0; y < n.y; ++y) for (int x = 0; x < n.x; ++x)
            sum += tex.sample(line, i.uv + ((float2(x, y) + 0.5f) / float2(n) - 0.5f) * p.zw / p.xy).rgb;
        return float4(sum / (n.x * n.y), 1);
    }
    // larger: Catmull-Rom, sharper than linear
    float2 at = i.uv * p.xy, c = floor(at - 0.5f) + 0.5f, f = at - c;
    float2 w[4] = {f * (-0.5f + f * (1 - 0.5f * f)), 1 + f * f * (-2.5f + 1.5f * f), f * (0.5f + f * (2 - 1.5f * f)), f * f * (-0.5f + 0.5f * f)};
    float3 sum = 0;
    for (int y = 0; y < 4; ++y) for (int x = 0; x < 4; ++x) sum += w[x].x * w[y].y * tex.sample(near, (c + float2(x - 1, y - 1)) / p.xy).rgb;
    return float4(saturate(sum), 1);
}
)";

// A display link with its thread. stop returns after the last tick.
@interface FVClock : NSObject
@property(copy) void (^tick)(CADisplayLink*);
- (void)startOn:(NSScreen*)s;
- (void)stop;
@end
@implementation FVClock { CADisplayLink* _link; dispatch_semaphore_t _done; std::atomic<bool> _stop; }
- (void)step:(CADisplayLink*)l { if (!_stop) self.tick(l); }
- (void)startOn:(NSScreen*)s {
    _done = dispatch_semaphore_create(0);
    _link = [s displayLinkWithTarget:self selector:@selector(step:)];
    NSThread* t = [[NSThread alloc] initWithBlock:^{
        pthread_setname_np("Video display");
        [self->_link addToRunLoop:NSRunLoop.currentRunLoop forMode:NSDefaultRunLoopMode];
        while (!self->_stop) @autoreleasepool { [NSRunLoop.currentRunLoop runMode:NSDefaultRunLoopMode beforeDate:[NSDate dateWithTimeIntervalSinceNow:0.1]]; }
        [self->_link invalidate];
        dispatch_semaphore_signal(self->_done);
    }];
    t.qualityOfService = NSQualityOfServiceUserInteractive;
    [t start];
}
- (void)stop { if (_stop.exchange(true)) return; dispatch_semaphore_wait(_done, dispatch_time(DISPATCH_TIME_NOW, NSEC_PER_SEC)); }
@end

namespace {
constexpr int prebuffer = 2, maxTarget = 6, maxQueue = maxTarget + 4;
struct Picture {
    id<MTLTexture> tex;
    int displayHeight = 0; // height of the whole picture (2 x the texture's for a field)
    int field = -1;        // -1 progressive, 0 top field, 1 bottom field
    double fps = 0;
    bool ok() const { return tex != nil; }
};
struct Video {
    id<MTLDevice> device;
    id<MTLCommandQueue> queue;
    id<MTLRenderPipelineState> pipe;
    CAMetalLayer* layer;
    std::mutex lock; // waiting, pool, clear
    std::deque<Picture> waiting;
    std::vector<id<MTLTexture>> pool;
    bool clear = false;
    std::atomic<int> perFrame{1};
    std::atomic<bool> redraw{true}, sized{false}, grab{false};
    std::atomic<int> width{0}, height{0};
    std::atomic<uint32_t> center{0};
    std::atomic<int64_t> presented{0}, repeated{0}, dropped{0};
    std::atomic<double> hz{0};
    std::atomic<void (*)(const char*)> stats{nullptr};

    // ---- receive thread ----
    id<MTLTexture> rent(int w, int h) {
        {
            std::lock_guard g(lock);
            while (!pool.empty()) {
                id<MTLTexture> t = pool.back();
                pool.pop_back();
                if (int(t.width) == w && int(t.height) == h) return t; // others are of the format before
            }
        }
        MTLTextureDescriptor* d = [MTLTextureDescriptor texture2DDescriptorWithPixelFormat:MTLPixelFormatBGRA8Unorm width:w height:h mipmapped:NO];
        d.storageMode = MTLStorageModeShared;
        d.usage = MTLTextureUsageShaderRead;
        return [device newTextureWithDescriptor:d];
    }
    void submit(const uint8_t* data, int w, int h, int stride, double fps, bool interlaced) {
        const int fields = interlaced && h >= 2 ? 2 : 1;
        perFrame = fields;
        for (int f = 0; f < fields; ++f) {
            const int rows = fields == 2 ? (h - f + 1) / 2 : h;
            Picture p;
            p.tex = rent(w, rows);
            if (!p.tex) return;
            const uint8_t* first = data + ptrdiff_t(f) * stride;
            const ptrdiff_t step = ptrdiff_t(stride) * fields;
            if (step > 0) [p.tex replaceRegion:MTLRegionMake2D(0, 0, w, rows) mipmapLevel:0 withBytes:first bytesPerRow:NSUInteger(step)];
            else for (int y = 0; y < rows; ++y) [p.tex replaceRegion:MTLRegionMake2D(0, y, w, 1) mipmapLevel:0 withBytes:first + y * step bytesPerRow:NSUInteger(w) * 4];
            p.displayHeight = h; p.field = fields == 2 ? f : -1; p.fps = fps * fields;
            std::lock_guard g(lock);
            waiting.push_back(p);
            while (int(waiting.size()) > maxQueue * fields) { pool.push_back(waiting.front().tex); waiting.pop_front(); ++dropped; } // no refresh (window hidden)
        }
    }

    // ---- display thread ----
    Picture shown;
    double gaps[31] = {}, interval = 0, acc = 0, last = 0;
    int gapPos = 0, gapCount = 0, target = prebuffer, windowMin = INT_MAX, windowLen = 0;
    bool started = false;
    struct { double since = 0, maxGap = 0, maxWork = 0; int presented = 0, repeats = 0, drops = 0, late = 0, qMin = INT_MAX, qMax = 0; } st;

    void restart() { gapPos = gapCount = 0; interval = last = 0; st = {}; redraw = true; } // another screen; no display thread is running
    void retire(const Picture& p) { if (p.ok()) pool.push_back(p.tex); }

    void tick(CADisplayLink* link) {
        const double now = link.timestamp; // of the refresh itself, not of the wake-up
        if (last > 0) {
            const double dt = now - last;
            st.maxGap = std::max(st.maxGap, dt);
            if (interval > 0 && dt > 1.5 * interval) ++st.late;
            if (dt > 0.003 && dt < 0.1) { gaps[gapPos] = dt; gapPos = (gapPos + 1) % 31; gapCount = std::min(gapCount + 1, 31); }
            if (gapCount >= 8) { double s[31]; std::copy_n(gaps, gapCount, s); std::sort(s, s + gapCount); interval = s[gapCount / 2]; }
        }
        last = now;
        if (interval > 0) hz = 1 / interval;
        if (sized.exchange(false)) { layer.drawableSize = CGSizeMake(std::max(1, width.load()), std::max(1, height.load())); redraw = true; }

        int queued;
        bool fresh = false;
        {
            std::lock_guard g(lock);
            const int pf = perFrame, lo = prebuffer * pf, hi = maxTarget * pf;
            target = std::clamp(target, lo, hi);
            if (pf == 2 && (target & 1)) ++target; // whole frames: keep the field order
            if (clear) {
                clear = false;
                shown = {};
                started = false; acc = 0; target = lo;
                redraw = true;
            }
            if (!started && int(waiting.size()) >= target) {
                started = true; acc = 1; windowMin = INT_MAX; windowLen = 0;
                // piled up while (re)starting: back to the target at once instead of one by one while playing
                while (int(waiting.size()) > target) { retire(waiting.front()); waiting.pop_front(); }
            } else if (started) {
                const double fps = !waiting.empty() ? waiting.front().fps : shown.fps;
                double ratio = fps > 0 && interval > 0 ? fps * interval : 1;
                if (std::abs(ratio - 1) < 0.02) ratio = 1; // same rate: exactly one per refresh
                acc += ratio;
            }
            if (started) {
                int due = int(acc);
                acc -= due;
                if (due > int(waiting.size())) { // ran empty (network gap, sender slower): repeat, refill to a bigger buffer
                    ++repeated; ++st.repeats;
                    due = int(waiting.size());
                    started = false; acc = 0;
                    target = std::min(hi, target + pf);
                }
                for (int i = 0; i < due; ++i) { retire(shown); shown = waiting.front(); waiting.pop_front(); fresh = true; }
                windowMin = std::min(windowMin, int(waiting.size()));
                if (++windowLen >= 100) { // clock drift: one whole frame less when the queue was never down at the target
                    for (int i = 0; i < pf && windowMin > target && !waiting.empty(); ++i) { retire(waiting.front()); waiting.pop_front(); ++dropped; ++st.drops; }
                    windowMin = INT_MAX; windowLen = 0;
                }
            }
            queued = int(waiting.size());
        }
        st.qMin = std::min(st.qMin, queued); st.qMax = std::max(st.qMax, queued);
        if (fresh || redraw || grab) { // else the layer keeps what it shows
            const double w0 = CACurrentMediaTime();
            redraw = false;
            if (draw()) { ++presented; ++st.presented; } else redraw = true;
            st.maxWork = std::max(st.maxWork, CACurrentMediaTime() - w0);
        }
        if (!st.since) st.since = now;
        else if (now - st.since >= 5) {
            if (shown.ok()) if (auto log = stats.load()) {
                char text[400];
                snprintf(text, sizeof text, "video presented=%d displayHz=%.2f srcFps=%.2f %dx%d%s repeats=%d drops=%d lateWakes=%d buffer=%d queueMin/Max=%d/%d maxRefreshGapMs=%.1f maxDrawMs=%.1f",
                    st.presented, hz.load(), shown.fps, int(shown.tex.width), shown.displayHeight, shown.field >= 0 ? " fields" : "", st.repeats, st.drops, st.late,
                    target, st.qMin, st.qMax, st.maxGap * 1000, st.maxWork * 1000);
                log(text);
            }
            st = {};
            st.since = now;
        }
    }
    bool draw() {
        @autoreleasepool {
            id<CAMetalDrawable> d = [layer nextDrawable];
            if (!d) return false;
            MTLRenderPassDescriptor* pass = [MTLRenderPassDescriptor renderPassDescriptor];
            pass.colorAttachments[0].texture = d.texture;
            pass.colorAttachments[0].loadAction = MTLLoadActionClear;
            pass.colorAttachments[0].storeAction = MTLStoreActionStore;
            pass.colorAttachments[0].clearColor = MTLClearColorMake(0, 0, 0, 1);
            id<MTLCommandBuffer> cmd = [queue commandBuffer];
            id<MTLRenderCommandEncoder> e = [cmd renderCommandEncoderWithDescriptor:pass];
            if (shown.ok()) {
                const double tw = d.texture.width, th = d.texture.height, sw = shown.tex.width, sh = shown.displayHeight;
                const double scale = std::min(tw / sw, th / sh), w = sw * scale, h = sh * scale;
                double x = (tw - w) / 2, y = (th - h) / 2;
                if (scale == 1) { x = floor(x); y = floor(y); }
                // a field is stretched to the full height and moved half a frame line up (top) or down (bottom): both line up in space
                if (shown.field >= 0) y += (shown.field == 0 ? -0.5 : 0.5) * h / sh;
                const float p[4] = {float(sw), float(shown.tex.height), float(sw / w), float(shown.tex.height / h)};
                [e setViewport:(MTLViewport){x, y, w, h, 0, 1}];
                [e setRenderPipelineState:pipe];
                [e setFragmentTexture:shown.tex atIndex:0];
                [e setFragmentBytes:p length:sizeof p atIndex:0];
                [e drawPrimitives:MTLPrimitiveTypeTriangle vertexStart:0 vertexCount:3];
            }
            [e endEncoding];
            id<MTLBuffer> back;
            if (grab) {
                back = [device newBufferWithLength:256 options:MTLResourceStorageModeShared];
                id<MTLBlitCommandEncoder> b = [cmd blitCommandEncoder];
                [b copyFromTexture:d.texture sourceSlice:0 sourceLevel:0 sourceOrigin:MTLOriginMake(d.texture.width / 2, d.texture.height / 2, 0) sourceSize:MTLSizeMake(1, 1, 1)
                          toBuffer:back destinationOffset:0 destinationBytesPerRow:256 destinationBytesPerImage:256];
                [b endEncoding];
            }
            [cmd presentDrawable:d];
            [cmd commit];
            [cmd waitUntilCompleted]; // then the picture's memory is free again
            if (back) { center = *static_cast<uint32_t*>(back.contents); grab = false; }
            return true;
        }
    }
};
Video* video;
NSView* view;
FVClock* theClock;
}

NSView* fvVideoView(void) {
    if (view) return view;
    auto v = new Video;
    v->device = MTLCreateSystemDefaultDevice();
    NSError* e = nil;
    id<MTLLibrary> lib = [v->device newLibraryWithSource:@(shaders) options:nil error:&e];
    MTLRenderPipelineDescriptor* pd = [[MTLRenderPipelineDescriptor alloc] init];
    pd.vertexFunction = [lib newFunctionWithName:@"vs"];
    pd.fragmentFunction = [lib newFunctionWithName:@"fs"];
    pd.colorAttachments[0].pixelFormat = MTLPixelFormatBGRA8Unorm;
    v->pipe = lib ? [v->device newRenderPipelineStateWithDescriptor:pd error:&e] : nil;
    if (!v->pipe) fvLog("video display: %s", e.localizedDescription.UTF8String);
    v->queue = [v->device newCommandQueue];
    CAMetalLayer* l = v->layer = [CAMetalLayer layer];
    l.device = v->device;
    l.pixelFormat = MTLPixelFormatBGRA8Unorm;
    l.framebufferOnly = NO;
    l.maximumDrawableCount = 3;
    l.displaySyncEnabled = YES;
    l.allowsNextDrawableTimeout = YES;
    CGColorSpaceRef srgb = CGColorSpaceCreateWithName(kCGColorSpaceSRGB); // the same colours as on an ordinary monitor, also on a wide-gamut screen
    l.colorspace = srgb;
    CGColorSpaceRelease(srgb);
    l.backgroundColor = CGColorGetConstantColor(kCGColorBlack);
    l.actions = @{@"bounds": NSNull.null, @"position": NSNull.null, @"contents": NSNull.null, @"contentsScale": NSNull.null};
    view = [[NSView alloc] initWithFrame:NSMakeRect(0, 0, 16, 9)];
    view.layer = l;
    view.wantsLayer = YES;
    video = v;
    return view;
}
void fvVideoResized(CGFloat scale) {
    if (!video) return;
    video->layer.contentsScale = scale;
    video->width = int(lround(view.bounds.size.width * scale));
    video->height = int(lround(view.bounds.size.height * scale));
    video->sized = true;
}
void fvVideoScreen(NSScreen* s) {
    if (!video || !s) return;
    [theClock stop];
    video->restart();
    theClock = [[FVClock alloc] init];
    theClock.tick = ^(CADisplayLink* l) { video->tick(l); };
    [theClock startOn:s];
}

// One BGRA/BGRX picture, copied. data is the first row, stride may be negative. Receive thread.
FV void fv_video_submit(const void* data, int w, int h, int stride, int rateN, int rateD, int interlaced) {
    if (!video || !data || w <= 0 || h <= 0 || w > 16384 || h > 16384 || abs(stride) < w * 4) return;
    @autoreleasepool { video->submit(static_cast<const uint8_t*>(data), w, h, stride, rateN > 0 && rateD > 0 ? double(rateN) / rateD : 0, interlaced != 0); }
}
// Black picture, queue emptied (disconnect), memory given back.
FV void fv_video_clear(void) {
    if (!video) return;
    std::lock_guard g(video->lock);
    video->waiting.clear();
    video->pool.clear();
    video->clear = true;
}
FV void fv_video_stats(void (*log)(const char*)) { if (video) video->stats = log; }
FV void fv_video_counts(double* hz, int64_t* presented, int64_t* repeated, int64_t* dropped) {
    *hz = video ? video->hz.load() : 0; *presented = video ? video->presented.load() : 0;
    *repeated = video ? video->repeated.load() : 0; *dropped = video ? video->dropped.load() : 0;
}
FV uint32_t fv_video_center(void) { // tests: the pixel in the middle of what is shown (B G R)
    if (!video) return 0;
    video->grab = true;
    for (int i = 0; i < 100 && video->grab; ++i) usleep(5000);
    return video->center;
}
