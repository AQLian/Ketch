#import <Foundation/Foundation.h>

// Unity 2021.3 UnityAppController posts { sessionIdentifier: completionBlock }.
// Register before Unity initializes C# so cold background launches work too.
@interface KetchTiercel : NSObject
+ (void)handleBackground:(void (^)(void))completion;
@end

@interface KetchBackground : NSObject
@end

@implementation KetchBackground
+ (void)load
{
    [[NSNotificationCenter defaultCenter] addObserver:self
        selector:@selector(receive:)
        name:@"kUnityHandleEventsForBackgroundURLSession" object:nil];
}

+ (void)receive:(NSNotification *)note
{
    NSString *key = [[NSBundle.mainBundle bundleIdentifier] stringByAppendingString:@".ketch.v1"];
    void (^completion)(void) = note.userInfo[key];
    if (completion) [KetchTiercel handleBackground:completion];
}
@end
