// The window: the page (WKWebView) with a hole, behind it the picture (video.mm). Full screen: a window of its own without a frame.
// The page is served through the scheme fvplayer:// (no network port).
#import "fvmac.h"
#import <WebKit/WebKit.h>
#import <QuartzCore/QuartzCore.h>
#include <pthread.h>

typedef void (*TextCallback)(const char*);
typedef void (*ActionCallback)(void*);
typedef int (*QuitCallback)(void);
// path -> bytes (kept until the next call from the same thread); mime is written. 0 = not found
typedef int (*ServeCallback)(const char* path, const uint8_t** data, int64_t* length, const char** mime);
static struct { TextCallback message, log; QuitCallback mayQuit; ServeCallback serve; ActionCallback run; } cb;

static NSWindow* window;
static NSWindow* full; // while the picture fills the screen
static WKWebView* web;
static NSRect hole = {{168, 178}, {1020, 574}}; // where the page wants the picture (from the top left)
static NSString* appTitle = @"FastVideo OMT Player";
static BOOL leaving;

void fvMain(void (^block)(void)) {
    CFRunLoopRef main = CFRunLoopGetMain();
    CFRunLoopPerformBlock(main, kCFRunLoopCommonModes, block);
    CFRunLoopWakeUp(main);
}
char* fvCopy(NSString* s) { return strdup(s.UTF8String ?: ""); }
void fvLog(const char* format, ...) {
    char text[600];
    va_list a;
    va_start(a, format);
    vsnprintf(text, sizeof text, format, a);
    va_end(a);
    if (cb.log) cb.log(text);
}
FV void fv_free(void* p) { free(p); }
FV void fv_main(void* context) { fvMain(^{ cb.run(context); }); }

static NSString* js(NSString* json) { // U+2028/2029 end a line in older JavaScript
    return [[json stringByReplacingOccurrencesOfString:@"\u2028" withString:@"\\u2028"] stringByReplacingOccurrencesOfString:@"\u2029" withString:@"\\u2029"];
}

// ---- the page ----
@interface FVWeb : WKWebView
@end
@implementation FVWeb
- (BOOL)acceptsFirstMouse:(NSEvent*)e { return YES; } // the first click on the window already works
@end

// ---- full screen ----
@interface FVFull : NSWindow
@end
@implementation FVFull
- (BOOL)canBecomeKeyWindow { return YES; }
- (BOOL)canBecomeMainWindow { return YES; }
@end
@interface FVFullView : NSView
@end
@implementation FVFullView
- (BOOL)acceptsFirstResponder { return YES; }
- (void)resetCursorRects { // no mouse pointer over the picture
    static NSCursor* none = [[NSCursor alloc] initWithImage:[[NSImage alloc] initWithSize:NSMakeSize(16, 16)] hotSpot:NSZeroPoint];
    [self addCursorRect:self.bounds cursor:none];
}
- (NSView*)hitTest:(NSPoint)p { return self; } // not the picture on it
- (void)mouseDown:(NSEvent*)e { if (e.clickCount == 2) fvMain(^{ cb.message("{\"cmd\":\"fullscreen\"}"); }); }
- (void)keyDown:(NSEvent*)e {
    if (e.modifierFlags & (NSEventModifierFlagCommand | NSEventModifierFlagControl | NSEventModifierFlagOption) || e.isARepeat) return;
    NSString* k = e.charactersIgnoringModifiers.lowercaseString;
    const char* m = e.keyCode == 53 || [k isEqualToString:@"f"] ? "{\"cmd\":\"fullscreen\"}" : [k isEqualToString:@"n"] ? "{\"cmd\":\"next\"}" : [k isEqualToString:@"p"] ? "{\"cmd\":\"prev\"}" : nullptr;
    if (m) fvMain(^{ cb.message(m); });
}
@end
static void placeVideo(void) {
    NSView* v = fvVideoView();
    [CATransaction begin];
    [CATransaction setDisableActions:YES];
    if (full) v.frame = full.contentView.bounds;
    else v.frame = NSMakeRect(hole.origin.x, window.contentView.bounds.size.height - hole.origin.y - hole.size.height, hole.size.width, hole.size.height);
    [CATransaction commit];
    fvVideoResized((full ?: window).backingScaleFactor);
}

@interface FVDelegate : NSObject <NSApplicationDelegate, NSWindowDelegate, WKUIDelegate, WKNavigationDelegate, WKScriptMessageHandler, WKURLSchemeHandler>
@end
@implementation FVDelegate

- (void)userContentController:(WKUserContentController*)c didReceiveScriptMessage:(WKScriptMessage*)m {
    if (![m.body isKindOfClass:NSString.class]) return;
    NSString* text = m.body;
    // later, outside WebKit's own call: a question box may follow
    fvMain(^{ cb.message(text.UTF8String); });
}
- (void)webView:(WKWebView*)v startURLSchemeTask:(id<WKURLSchemeTask>)task {
    NSURL* url = task.request.URL;
    const uint8_t* data = nullptr;
    int64_t length = 0;
    const char* mime = "text/plain";
    const bool found = cb.serve((url.path.length ? url.path : @"/").UTF8String, &data, &length, &mime) != 0;
    NSHTTPURLResponse* r = [[NSHTTPURLResponse alloc] initWithURL:url statusCode:found ? 200 : 404 HTTPVersion:@"HTTP/1.1"
        headerFields:@{@"Content-Type": @(mime), @"Cache-Control": @"no-store", @"Access-Control-Allow-Origin": @"*"}];
    [task didReceiveResponse:r];
    if (found) [task didReceiveData:[NSData dataWithBytes:data length:NSUInteger(length)]];
    [task didFinish];
}
- (void)webView:(WKWebView*)v stopURLSchemeTask:(id<WKURLSchemeTask>)task {}

// the page never leaves the program's own content
- (void)webView:(WKWebView*)v decidePolicyForNavigationAction:(WKNavigationAction*)a decisionHandler:(void (^)(WKNavigationActionPolicy))decide {
    decide([a.request.URL.scheme isEqualToString:@"fvplayer"] ? WKNavigationActionPolicyAllow : WKNavigationActionPolicyCancel);
}
- (void)webViewWebContentProcessDidTerminate:(WKWebView*)v { // it would stay white; the picture is not concerned
    fvLog("the page's process ended, loading it again");
    [v reload];
}
- (void)webView:(WKWebView*)v runJavaScriptConfirmPanelWithMessage:(NSString*)m initiatedByFrame:(WKFrameInfo*)f completionHandler:(void (^)(BOOL))done {
    NSAlert* a = [[NSAlert alloc] init];
    a.messageText = appTitle;
    a.informativeText = m;
    [a addButtonWithTitle:@"OK"];
    [a addButtonWithTitle:@"Cancel"].keyEquivalent = @"\033";
    [a beginSheetModalForWindow:window completionHandler:^(NSModalResponse r) { done(r == NSAlertFirstButtonReturn); }];
}
- (void)webView:(WKWebView*)v runJavaScriptAlertPanelWithMessage:(NSString*)m initiatedByFrame:(WKFrameInfo*)f completionHandler:(void (^)(void))done {
    NSAlert* a = [[NSAlert alloc] init];
    a.messageText = appTitle;
    a.informativeText = m;
    [a beginSheetModalForWindow:window completionHandler:^(NSModalResponse r) { done(); }];
}

// ---- program and window: closing the window ends the player, as on Windows ----
- (NSApplicationTerminateReply)applicationShouldTerminate:(NSApplication*)app {
    if (NSApp.modalWindow) return NSTerminateCancel; // a question is open
    if (cb.mayQuit && !cb.mayQuit()) return NSTerminateCancel;
    leaving = YES;
    return NSTerminateNow;
}
- (BOOL)windowShouldClose:(NSWindow*)w { fvMain(^{ [NSApp terminate:nil]; }); return NO; }
- (void)windowDidChangeScreen:(NSNotification*)n { if (!full) { fvVideoScreen(window.screen); placeVideo(); } }
- (void)windowDidChangeBackingProperties:(NSNotification*)n { placeVideo(); }
- (void)screensChanged:(NSNotification*)n { // a monitor came or went, or has another mode
    if (full) {
        NSScreen* s = full.screen ?: window.screen ?: NSScreen.mainScreen;
        [full setFrame:s.frame display:YES];
        fvVideoScreen(s);
    } else fvVideoScreen(window.screen ?: NSScreen.mainScreen);
    placeVideo();
}
// Full screen with one monitor: another program chosen with Cmd-Tab comes to the front, as on Windows. With several monitors
// work on another one must not bring the menu bar over the picture.
- (void)applicationDidResignActive:(NSNotification*)n { if (NSScreen.screens.count < 2) full.level = NSNormalWindowLevel; }
- (void)applicationDidBecomeActive:(NSNotification*)n { full.level = NSMainMenuWindowLevel + 1; }
- (BOOL)applicationShouldHandleReopen:(NSApplication*)app hasVisibleWindows:(BOOL)flag { [self show:nil]; return NO; }
- (void)show:(id)s { [full ?: window makeKeyAndOrderFront:nil]; [NSApp activateIgnoringOtherApps:YES]; }
- (void)reload:(id)s { [web reload]; }
- (void)command:(NSMenuItem*)item { cb.message([NSString stringWithFormat:@"{\"cmd\":\"%@\"}", item.representedObject].UTF8String); }
@end
static FVDelegate* delegate;

static NSMenu* submenu(NSMenu* bar, NSString* title) {
    NSMenuItem* item = [[NSMenuItem alloc] init];
    item.submenu = [[NSMenu alloc] initWithTitle:title];
    [bar addItem:item];
    return item.submenu;
}
static void command(NSMenu* m, NSString* title, NSString* cmd, NSString* key) {
    NSMenuItem* i = [m addItemWithTitle:title action:@selector(command:) keyEquivalent:key];
    i.target = delegate;
    i.representedObject = cmd;
}
static void makeMenu(void) {
    NSMenu* bar = [[NSMenu alloc] init];
    NSMenu* app = submenu(bar, appTitle);
    [app addItemWithTitle:[@"About " stringByAppendingString:appTitle] action:@selector(orderFrontStandardAboutPanel:) keyEquivalent:@""];
    [app addItem:NSMenuItem.separatorItem];
    command(app, @"Settings…", @"settings", @",");
    [app addItem:NSMenuItem.separatorItem];
    [app addItemWithTitle:[@"Hide " stringByAppendingString:appTitle] action:@selector(hide:) keyEquivalent:@"h"];
    [app addItem:NSMenuItem.separatorItem];
    [app addItemWithTitle:[@"Quit " stringByAppendingString:appTitle] action:@selector(terminate:) keyEquivalent:@"q"];
    NSMenu* source = submenu(bar, @"Source"); // the keys N, P and F alone are handled by the page
    command(source, @"Next Source", @"next", @"");
    command(source, @"Previous Source", @"prev", @"");
    command(source, @"Fullscreen", @"fullscreen", @"f");
    // without an Edit menu, Cmd-C/V/X/A do nothing in the fields of the page
    NSMenu* edit = submenu(bar, @"Edit");
    [edit addItemWithTitle:@"Undo" action:@selector(undo:) keyEquivalent:@"z"];
    [edit addItemWithTitle:@"Redo" action:@selector(redo:) keyEquivalent:@"Z"];
    [edit addItem:NSMenuItem.separatorItem];
    [edit addItemWithTitle:@"Cut" action:@selector(cut:) keyEquivalent:@"x"];
    [edit addItemWithTitle:@"Copy" action:@selector(copy:) keyEquivalent:@"c"];
    [edit addItemWithTitle:@"Paste" action:@selector(paste:) keyEquivalent:@"v"];
    [edit addItemWithTitle:@"Select All" action:@selector(selectAll:) keyEquivalent:@"a"];
    NSMenu* win = submenu(bar, @"Window");
    [win addItemWithTitle:@"Minimize" action:@selector(performMiniaturize:) keyEquivalent:@"m"];
    [win addItem:NSMenuItem.separatorItem];
    [win addItemWithTitle:appTitle action:@selector(show:) keyEquivalent:@"0"].target = delegate;
    NSApp.windowsMenu = win;
    NSApp.mainMenu = bar;
}

FV void fv_init(TextCallback message, TextCallback log, QuitCallback mayQuit, ServeCallback serve, ActionCallback run) { cb = {message, log, mayQuit, serve, run}; }

// Runs the program until it quits. withWindow = 0: tests without a window.
FV void fv_run(int withWindow) {
    @autoreleasepool {
        [NSApplication sharedApplication];
        NSApp.activationPolicy = withWindow ? NSApplicationActivationPolicyRegular : NSApplicationActivationPolicyAccessory;
        delegate = [[FVDelegate alloc] init];
        if (withWindow) {
            NSApp.delegate = delegate;
            makeMenu();
            // one fixed size, as on Windows; on a small screen the picture gets smaller and all controls stay
            NSRect s = NSScreen.mainScreen.visibleFrame;
            const CGFloat bar = 28, w = MIN(1196, s.size.width), h = MIN(784, s.size.height - bar);
            window = [[NSWindow alloc] initWithContentRect:NSMakeRect(NSMidX(s) - w / 2, NSMidY(s) - (h + bar) / 2, w, h)
                styleMask:NSWindowStyleMaskTitled | NSWindowStyleMaskClosable | NSWindowStyleMaskMiniaturizable
                backing:NSBackingStoreBuffered defer:NO];
            window.title = appTitle;
            window.releasedWhenClosed = NO;
            window.delegate = delegate;
            window.collectionBehavior = NSWindowCollectionBehaviorFullScreenNone;
            window.appearance = [NSAppearance appearanceNamed:NSAppearanceNameDarkAqua]; // the page is dark: menus of the page too
            window.backgroundColor = [NSColor colorWithSRGBRed:11 / 255.0 green:37 / 255.0 blue:71 / 255.0 alpha:1];
            WKWebViewConfiguration* cfg = [[WKWebViewConfiguration alloc] init];
            [cfg.userContentController addScriptMessageHandler:delegate name:@"fv"];
            [cfg setURLSchemeHandler:delegate forURLScheme:@"fvplayer"];
            // the page goes on at full speed when another window covers it (meters)
            @try { [cfg.preferences setValue:@NO forKey:@"pageVisibilityBasedProcessSuppressionEnabled"]; } @catch (NSException*) {}
            web = [[FVWeb alloc] initWithFrame:window.contentView.bounds configuration:cfg];
            web.autoresizingMask = NSViewWidthSizable | NSViewHeightSizable;
            web.UIDelegate = delegate;
            web.navigationDelegate = delegate;
            [web setValue:@NO forKey:@"drawsBackground"]; // no white flash before the page draws
            if (@available(macOS 13.3, *)) web.inspectable = YES;
            NSView* all = [[NSView alloc] initWithFrame:window.contentView.bounds];
            all.wantsLayer = YES;
            window.contentView = all;
            [all addSubview:fvVideoView()]; // behind the page
            [all addSubview:web];
            [web loadRequest:[NSURLRequest requestWithURL:[NSURL URLWithString:@"fvplayer://app/index.html"]]];
            [window makeFirstResponder:web];
            if (!getenv("FVP_TEST_BACK")) { // tests while somebody works on this Mac: the window stays away
                [window makeKeyAndOrderFront:nil];
                [NSApp activateIgnoringOtherApps:YES];
            }
            fvVideoScreen(window.screen ?: NSScreen.mainScreen);
            placeVideo();
            [NSNotificationCenter.defaultCenter addObserver:delegate selector:@selector(screensChanged:) name:NSApplicationDidChangeScreenParametersNotification object:nil];
        }
        [NSApp run];
    }
}
// Ends the program; the question whether it may was put already (update, restart).
FV void fv_quit(void) { fvMain(^{ [NSApp terminate:nil]; }); }

FV void fv_post(const char* json) {
    if (!web || leaving) return;
    [web evaluateJavaScript:[NSString stringWithFormat:@"window.fvMessage&&fvMessage(%@)", js(@(json))] completionHandler:nil];
}
static NSButton* buttonNamed(NSView* v, NSString* name) {
    if ([v isKindOfClass:NSButton.class] && [((NSButton*)v).title isEqualToString:name]) return (NSButton*)v;
    for (NSView* s in v.subviews) if (NSButton* b = buttonNamed(s, name)) return b;
    return nil;
}
// tests: a script for the page, or "!Name" = press that button of the open question, "!quit" = Cmd-Q
FV void fv_script(const char* text) {
    if (!strcmp(text, "!quit")) { [NSApp terminate:nil]; return; }
    if (*text == '!') { [buttonNamed(NSApp.modalWindow.contentView, @(text + 1)) performClick:nil]; return; }
    [web evaluateJavaScript:@(text) completionHandler:^(id r, NSError* e) { fvLog("script: %s", [NSString stringWithFormat:@"%@", e ?: r].UTF8String); }];
}
// ---- the picture: in the hole of the page, or on the whole screen ----
FV void fv_hole(double x, double y, double w, double h) { hole = NSMakeRect(x, y, w, h); placeVideo(); }
FV void fv_fullscreen(int on) {
    if (!window || on == (full != nil)) return;
    if (on) {
        NSScreen* s = window.screen ?: NSScreen.mainScreen;
        full = [[FVFull alloc] initWithContentRect:s.frame styleMask:NSWindowStyleMaskBorderless backing:NSBackingStoreBuffered defer:NO];
        full.releasedWhenClosed = NO;
        full.animationBehavior = NSWindowAnimationBehaviorNone;
        full.level = NSMainMenuWindowLevel + 1; // above the menu bar and the Dock
        full.collectionBehavior = NSWindowCollectionBehaviorFullScreenNone | NSWindowCollectionBehaviorManaged;
        full.backgroundColor = NSColor.blackColor;
        full.title = appTitle;
        full.delegate = delegate;
        full.contentView = [[FVFullView alloc] initWithFrame:NSMakeRect(0, 0, s.frame.size.width, s.frame.size.height)];
        [full.contentView addSubview:fvVideoView()];
        placeVideo();
        [full makeFirstResponder:full.contentView];
        if (!getenv("FVP_TEST_BACK")) {
            [full makeKeyAndOrderFront:nil];
            [NSApp activateIgnoringOtherApps:YES];
        }
        [window orderOut:nil];
    } else {
        NSWindow* f = full;
        full = nil;
        [window.contentView addSubview:fvVideoView() positioned:NSWindowBelow relativeTo:web];
        placeVideo();
        if (!getenv("FVP_TEST_BACK")) [window makeKeyAndOrderFront:nil];
        [window makeFirstResponder:web];
        f.delegate = nil;
        [f orderOut:nil];
        if (window.screen) fvVideoScreen(window.screen);
    }
}

// ---- questions and file windows (main thread) ----
// buttons: separated by "|", the first one is at the right. Returns its number. Return = button def, Esc = the last one.
FV int fv_ask(const char* text, const char* buttons, int def, int warning) {
    @autoreleasepool {
        NSAlert* a = [[NSAlert alloc] init];
        a.alertStyle = warning ? NSAlertStyleCritical : NSAlertStyleInformational;
        NSString* t = @(text);
        const NSRange cut = [t rangeOfString:@"\n\n"]; // first paragraph bold, as macOS does it
        if (t.length < 90 || cut.location == NSNotFound || cut.location > 160) { a.messageText = appTitle; a.informativeText = t; }
        else { a.messageText = [t substringToIndex:cut.location]; a.informativeText = [t substringFromIndex:cut.location + 2]; }
        NSArray<NSString*>* b = [@(buttons) componentsSeparatedByString:@"|"];
        for (NSUInteger i = 0; i < b.count; ++i) {
            NSButton* button = [a addButtonWithTitle:b[i]];
            button.keyEquivalent = int(i) == def ? @"\r" : i == b.count - 1 ? @"\033" : @"";
        }
        [NSApp activateIgnoringOtherApps:YES];
        return int([a runModal] - NSAlertFirstButtonReturn);
    }
}
FV void fv_open_url(const char* url) {
    @autoreleasepool { [NSWorkspace.sharedWorkspace openURL:[NSURL URLWithString:@(url)]]; }
}

// path of a file in the program, shown with the program the user has for it
FV void fv_open_file(const char* path) {
    @autoreleasepool { [NSWorkspace.sharedWorkspace openURL:[NSURL fileURLWithPath:@(path)]]; }
}

// ---- while a source is connected neither the screen nor the Mac goes to sleep, and the timers stay exact ----
FV void fv_awake(int on) {
    static id<NSObject> activity;
    if (on && !activity) activity = [NSProcessInfo.processInfo beginActivityWithOptions:NSActivityUserInitiated | NSActivityLatencyCritical | NSActivityIdleDisplaySleepDisabled reason:@"playback"];
    if (!on && activity) { [NSProcessInfo.processInfo endActivity:activity]; activity = nil; }
}
FV void fv_thread_high(void) { pthread_set_qos_class_self_np(QOS_CLASS_USER_INTERACTIVE, 0); }
