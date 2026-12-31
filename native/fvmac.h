// Native macOS side of the FastVideo OMT Player: C functions called from C# (mac/Native.cs). Strings returned as char* are
// UTF-8 and freed with fv_free. Taken from the FastVideo Media Player and cut down to what this program needs.
#pragma once
#include <stdint.h>
#define FV extern "C" __attribute__((visibility("default")))

#ifdef __OBJC__
#import <Cocoa/Cocoa.h>
// Runs a block on the main thread, also while a question box is open. dispatch_async(main) would not: a question opened inside
// such a block holds up the whole main queue until it is answered.
void fvMain(void (^block)(void));
char* fvCopy(NSString* s);
NSView* fvVideoView(void);                  // the picture (video.mm), one per process
void fvVideoResized(CGFloat scale);         // main thread, after its size or place changed
void fvVideoScreen(NSScreen* s);            // main thread: the screen whose refresh paces the picture
#endif
void fvLog(const char* format, ...) __attribute__((format(printf, 1, 2)));
