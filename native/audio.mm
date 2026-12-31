// Sound output on the default device of the Mac: the ring of the Windows version (AudioRing in AudioOutput.cs, same numbers) with
// an output unit that follows the default device. The ring is native, so no garbage collection ever stands in the sound thread.
#import "fvmac.h"
#import <AudioToolbox/AudioToolbox.h>
#import <CoreAudio/CoreAudio.h>
#include <algorithm>
#include <atomic>
#include <cfloat>
#include <cmath>
#include <memory>
#include <os/lock.h>
#include <time.h>
#include <vector>

namespace {
// Stereo buffer between the network (sender's clock) and the sound device (its own clock). The lowest level of each second is held
// at a small target by reading minimally faster or slower (0.3 % at most, not audible). After running empty the target grows by
// 10 ms, up to 100 ms, for networks that deliver in bursts.
struct Ring {
    static constexpr double maxAdjust = 0.003;
    os_unfair_lock lock = OS_UNFAIR_LOCK_INIT;
    const int rate, capacity; // frames, one second
    std::vector<float> data;
    int64_t write = 0;
    double read = 0, step = 1, windowMin = DBL_MAX;
    bool filling = true;
    int target, packet = 0, windowFrames = 0;
    float gain = 0, lastL = 0, lastR = 0; // short fade in after a gap: no click
    int underruns = 0, skips = 0;
    explicit Ring(int r) : rate(r), capacity(r), data(size_t(r) * 2), target(r / 50) {}

    void put(const float* stereo, int frames) {
        frames = std::min(frames, capacity / 2);
        os_unfair_lock_lock(&lock);
        packet = std::max(frames, packet - packet / 64);
        for (int i = 0; i < frames; ++i) {
            const size_t at = size_t((write + i) % capacity) * 2;
            data[at] = stereo[i * 2];
            data[at + 1] = stereo[i * 2 + 1];
        }
        write += frames;
        if (write - read > target + packet + rate / 5) { // a burst after a network gap: straight back to the normal delay
            read = double(write - target - packet);
            gain = 0;
            windowMin = DBL_MAX;
            windowFrames = 0;
            if (!filling) ++skips;
        }
        os_unfair_lock_unlock(&lock);
    }
    static float cubic(float a, float b, float c, float d, float t) { return b + 0.5f * t * (c - a + t * (2 * a - 5 * b + 4 * c - d + t * (3 * (b - c) + d - a))); }
    void sample() { // cubic between the samples; on a whole position this is the sample itself
        const int64_t i = int64_t(read);
        const float t = float(read - double(i));
        const float* b = &data[size_t(i % capacity) * 2];
        if (t == 0) { lastL = b[0]; lastR = b[1]; return; }
        const float *a = &data[size_t(std::max<int64_t>(0, i - 1) % capacity) * 2], *c = &data[size_t((i + 1) % capacity) * 2], *d = &data[size_t((i + 2) % capacity) * 2];
        lastL = cubic(a[0], b[0], c[0], d[0], t);
        lastR = cubic(a[1], b[1], c[1], d[1], t);
    }
    void get(float* out, int frames) {
        os_unfair_lock_lock(&lock);
        if (filling && write - read >= target + packet && write > 0) { filling = false; gain = 0; windowMin = DBL_MAX; windowFrames = 0; }
        const float fade = 1 / (rate * 0.005f);
        for (int i = 0; i < frames; ++i) {
            if (!filling && read + 3 > write) { filling = true; ++underruns; target = std::min(rate / 10, target + rate / 100); }
            if (filling) { lastL *= 0.98f; lastR *= 0.98f; } // fade out instead of a hard edge
            else {
                gain = std::min(1.f, gain + fade);
                sample();
                lastL *= gain; lastR *= gain;
                read += step;
            }
            out[i * 2] = lastL;
            out[i * 2 + 1] = lastR;
        }
        if (!filling) { // lowest level of a second against the target; the difference is made up within ~10 s
            windowMin = std::min(windowMin, write - read);
            windowFrames += frames;
            if (windowFrames >= rate) {
                const double adjust = std::clamp((windowMin - target) / rate / 10, -maxAdjust, maxAdjust);
                step += 0.4 * (1 + adjust - step);
                windowMin = DBL_MAX;
                windowFrames = 0;
            }
        }
        os_unfair_lock_unlock(&lock);
    }
};
uint64_t nowMs() { return clock_gettime_nsec_np(CLOCK_UPTIME_RAW) / 1000000; }

struct Output {
    AudioUnit unit = nullptr;
    Ring ring;
    std::atomic<uint64_t> called{nowMs()};
    explicit Output(int rate) : ring(rate) {}
    static OSStatus render(void* self, AudioUnitRenderActionFlags*, const AudioTimeStamp*, UInt32, UInt32 n, AudioBufferList* out) {
        auto o = static_cast<Output*>(self);
        o->ring.get(static_cast<float*>(out->mBuffers[0].mData), int(n));
        o->called.store(nowMs(), std::memory_order_relaxed);
        return noErr;
    }
};
std::atomic<int> changes{0};
OSStatus changed(AudioObjectID, UInt32, const AudioObjectPropertyAddress*, void*) { ++changes; return noErr; }
constexpr AudioObjectPropertyAddress defaultOutput = {kAudioHardwarePropertyDefaultOutputDevice, kAudioObjectPropertyScopeGlobal, kAudioObjectPropertyElementMain};
}

// Counts how often another device became the default one.
FV int fv_audio_changes(void) {
    static const OSStatus once = AudioObjectAddPropertyListener(kAudioObjectSystemObject, &defaultOutput, changed, nullptr);
    (void)once;
    return changes;
}
// Interleaved stereo float at any rate on the default device. nullptr: error text in *text, else the device's name.
FV void* fv_audio_open(int rate, char** text) {
    @autoreleasepool {
        AudioObjectID device = 0;
        UInt32 n = sizeof device;
        if (AudioObjectGetPropertyData(kAudioObjectSystemObject, &defaultOutput, 0, nullptr, &n, &device) || !device) { *text = strdup("no output device"); return nullptr; }
        AudioObjectPropertyAddress a = {kAudioObjectPropertyName, kAudioObjectPropertyScopeGlobal, kAudioObjectPropertyElementMain};
        CFStringRef s = nullptr;
        n = sizeof s;
        NSString* name = AudioObjectGetPropertyData(device, &a, 0, nullptr, &n, &s) == noErr && s ? CFBridgingRelease(s) : @"default device";
        auto o = std::make_unique<Output>(rate);
        AudioComponentDescription want = {kAudioUnitType_Output, kAudioUnitSubType_DefaultOutput, kAudioUnitManufacturer_Apple, 0, 0};
        AudioComponent c = AudioComponentFindNext(nullptr, &want);
        OSStatus e = c ? AudioComponentInstanceNew(c, &o->unit) : -1;
        AudioStreamBasicDescription f = {double(rate), kAudioFormatLinearPCM, kAudioFormatFlagIsFloat | kAudioFormatFlagIsPacked, 8, 1, 8, 2, 32, 0};
        AURenderCallbackStruct r = {Output::render, o.get()};
        if (!e) e = AudioUnitSetProperty(o->unit, kAudioUnitProperty_StreamFormat, kAudioUnitScope_Input, 0, &f, sizeof f);
        if (!e) e = AudioUnitSetProperty(o->unit, kAudioUnitProperty_SetRenderCallback, kAudioUnitScope_Input, 0, &r, sizeof r);
        if (!e) e = AudioUnitInitialize(o->unit);
        if (!e) e = AudioOutputUnitStart(o->unit);
        if (e) {
            if (o->unit) AudioComponentInstanceDispose(o->unit);
            *text = fvCopy([NSString stringWithFormat:@"%@: error %d", name, int(e)]);
            return nullptr;
        }
        *text = fvCopy(name);
        return o.release();
    }
}
FV void fv_audio_write(void* handle, const float* stereo, int frames) { static_cast<Output*>(handle)->ring.put(stereo, frames); }
// Milliseconds since the device last asked for sound: grows when it has stopped.
FV int fv_audio_status(void* handle, double* levelMs, int* underruns, int* skips) {
    auto o = static_cast<Output*>(handle);
    os_unfair_lock_lock(&o->ring.lock);
    *levelMs = (o->ring.write - o->ring.read) * 1000 / o->ring.rate;
    *underruns = o->ring.underruns; *skips = o->ring.skips;
    os_unfair_lock_unlock(&o->ring.lock);
    const uint64_t called = o->called.load(), now = nowMs();
    return now > called ? int(now - called) : 0;
}
FV void fv_audio_close(void* handle) {
    auto o = static_cast<Output*>(handle);
    AudioOutputUnitStop(o->unit);
    AudioUnitUninitialize(o->unit);
    AudioComponentInstanceDispose(o->unit);
    delete o;
}
// tests: the ring alone, with clocks of the test's choice
FV void* fv_ring_create(int rate) { return new Ring(rate); }
FV void fv_ring_put(void* r, const float* s, int n) { static_cast<Ring*>(r)->put(s, n); }
FV void fv_ring_get(void* r, float* s, int n) { static_cast<Ring*>(r)->get(s, n); }
FV double fv_ring_state(void* h, int* underruns, int* skips) { auto r = static_cast<Ring*>(h); *underruns = r->underruns; *skips = r->skips; return (r->write - r->read) * 1000 / r->rate; }
FV void fv_ring_free(void* r) { delete static_cast<Ring*>(r); }
