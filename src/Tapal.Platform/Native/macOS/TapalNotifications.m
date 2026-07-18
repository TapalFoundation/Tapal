#import <Foundation/Foundation.h>
#import <UserNotifications/UserNotifications.h>

static const long TapalNotificationTimeoutNanoseconds = 10L * NSEC_PER_SEC;
static NSString *const TapalActivationTargetKey = @"tapalActivationTarget";
typedef void (*TapalNotificationActivationCallback)(const char *target);

static TapalNotificationActivationCallback s_tapalActivationCallback;
static NSString *s_tapalPendingActivationTarget;

static NSObject *TapalActivationLock(void)
{
    static NSObject *lock;
    static dispatch_once_t onceToken;
    dispatch_once(&onceToken, ^{
        lock = [[NSObject alloc] init];
    });
    return lock;
}

static NSArray<NSString *> *TapalActivationTargets(void)
{
    return @[
        @"mail",
        @"cleaning",
        @"calendar",
        @"account-settings",
        @"mail-safety",
        @"notification-settings",
        @"support"
    ];
}

static NSString *TapalActionTitle(NSString *target)
{
    if ([target isEqualToString:@"cleaning"])
    {
        return @"Open Cleanup";
    }
    if ([target isEqualToString:@"calendar"])
    {
        return @"Open Calendar";
    }
    if ([target isEqualToString:@"account-settings"])
    {
        return @"Review Account";
    }
    if ([target isEqualToString:@"mail-safety"])
    {
        return @"Review Safety";
    }
    if ([target isEqualToString:@"notification-settings"])
    {
        return @"Notification Settings";
    }
    if ([target isEqualToString:@"support"])
    {
        return @"Open Support";
    }

    return @"Open Mail";
}

static NSString *TapalCategoryIdentifier(NSString *target)
{
    return [@"tapal.navigation." stringByAppendingString:target];
}

static BOOL TapalIsKnownActivationTarget(NSString *target)
{
    return target.length > 0 && [TapalActivationTargets() containsObject:target];
}

static void TapalPublishActivation(NSString *target)
{
    if (!TapalIsKnownActivationTarget(target))
    {
        return;
    }

    TapalNotificationActivationCallback callback = NULL;
    @synchronized(TapalActivationLock())
    {
        s_tapalPendingActivationTarget = [target copy];
        callback = s_tapalActivationCallback;
    }

    if (callback != NULL)
    {
        callback(target.UTF8String);
        @synchronized(TapalActivationLock())
        {
            if ([s_tapalPendingActivationTarget isEqualToString:target])
            {
                s_tapalPendingActivationTarget = nil;
            }
        }
    }
}

@interface TapalNotificationCenterDelegate : NSObject <UNUserNotificationCenterDelegate>
@end

@implementation TapalNotificationCenterDelegate

- (void)userNotificationCenter:(UNUserNotificationCenter *)center
       willPresentNotification:(UNNotification *)notification
         withCompletionHandler:(void (^)(UNNotificationPresentationOptions options))completionHandler
{
    completionHandler(
        UNNotificationPresentationOptionBanner |
        UNNotificationPresentationOptionList |
        UNNotificationPresentationOptionSound);
}

- (void)userNotificationCenter:(UNUserNotificationCenter *)center
didReceiveNotificationResponse:(UNNotificationResponse *)response
         withCompletionHandler:(void (^)(void))completionHandler
{
    NSString *actionIdentifier = response.actionIdentifier;
    if ([actionIdentifier isEqualToString:UNNotificationDefaultActionIdentifier] ||
        [actionIdentifier hasPrefix:@"tapal.open."])
    {
        NSString *target = response.notification.request.content.userInfo[TapalActivationTargetKey];
        TapalPublishActivation(target);
    }

    completionHandler();
}

@end

static TapalNotificationCenterDelegate *s_tapalNotificationDelegate;
static UNUserNotificationCenter *s_tapalNotificationCenter;

static UNUserNotificationCenter *TapalNotificationCenter(void)
{
    static dispatch_once_t onceToken;
    dispatch_once(&onceToken, ^{
        @try
        {
            s_tapalNotificationCenter = [UNUserNotificationCenter currentNotificationCenter];
            s_tapalNotificationDelegate = [[TapalNotificationCenterDelegate alloc] init];
            s_tapalNotificationCenter.delegate = s_tapalNotificationDelegate;

            NSMutableSet<UNNotificationCategory *> *categories = [NSMutableSet set];
            for (NSString *target in TapalActivationTargets())
            {
                NSString *actionIdentifier = [@"tapal.open." stringByAppendingString:target];
                UNNotificationAction *action = [UNNotificationAction
                    actionWithIdentifier:actionIdentifier
                    title:TapalActionTitle(target)
                    options:UNNotificationActionOptionForeground];
                UNNotificationCategory *category = [UNNotificationCategory
                    categoryWithIdentifier:TapalCategoryIdentifier(target)
                    actions:@[action]
                    intentIdentifiers:@[]
                    options:UNNotificationCategoryOptionNone];
                [categories addObject:category];
            }
            [s_tapalNotificationCenter setNotificationCategories:categories];
        }
        @catch (NSException *exception)
        {
            s_tapalNotificationCenter = nil;
            s_tapalNotificationDelegate = nil;
        }
    });

    return s_tapalNotificationCenter;
}

static int TapalWait(dispatch_semaphore_t semaphore)
{
    return dispatch_semaphore_wait(
        semaphore,
        dispatch_time(DISPATCH_TIME_NOW, TapalNotificationTimeoutNanoseconds)) == 0 ? 0 : -2;
}

__attribute__((visibility("default")))
int tapal_notifications_initialize(void)
{
    return TapalNotificationCenter() == nil ? -1 : 0;
}

__attribute__((visibility("default")))
int tapal_notifications_set_activation_callback(TapalNotificationActivationCallback callback)
{
    if (callback == NULL)
    {
        return -1;
    }

    NSString *pending = nil;
    @synchronized(TapalActivationLock())
    {
        s_tapalActivationCallback = callback;
        pending = s_tapalPendingActivationTarget;
        s_tapalPendingActivationTarget = nil;
    }

    if (pending != nil)
    {
        callback(pending.UTF8String);
    }

    return 0;
}

__attribute__((visibility("default")))
int tapal_notifications_get_authorization_status(void)
{
    UNUserNotificationCenter *center = TapalNotificationCenter();
    if (center == nil)
    {
        return -1;
    }

    __block NSInteger status = -1;
    dispatch_semaphore_t semaphore = dispatch_semaphore_create(0);
    [center getNotificationSettingsWithCompletionHandler:^(UNNotificationSettings *settings) {
        status = settings.authorizationStatus;
        dispatch_semaphore_signal(semaphore);
    }];

    return TapalWait(semaphore) == 0 ? (int)status : -2;
}

__attribute__((visibility("default")))
int tapal_notifications_request_authorization(void)
{
    UNUserNotificationCenter *center = TapalNotificationCenter();
    if (center == nil)
    {
        return -1;
    }

    __block int result = -1;
    dispatch_semaphore_t semaphore = dispatch_semaphore_create(0);
    UNAuthorizationOptions options =
        UNAuthorizationOptionAlert |
        UNAuthorizationOptionSound |
        UNAuthorizationOptionBadge;
    [center requestAuthorizationWithOptions:options completionHandler:^(BOOL granted, NSError *error) {
        result = error == nil ? (granted ? 1 : 0) : -1;
        dispatch_semaphore_signal(semaphore);
    }];

    if (TapalWait(semaphore) != 0)
    {
        return -2;
    }

    return result;
}

__attribute__((visibility("default")))
int tapal_notifications_deliver(
    const char *identifier,
    const char *title,
    const char *body,
    const char *activationTarget)
{
    if (identifier == NULL || title == NULL || body == NULL || activationTarget == NULL)
    {
        return -1;
    }

    NSString *requestIdentifier = [NSString stringWithUTF8String:identifier];
    NSString *requestTitle = [NSString stringWithUTF8String:title];
    NSString *requestBody = [NSString stringWithUTF8String:body];
    NSString *requestActivationTarget = [NSString stringWithUTF8String:activationTarget];
    if (requestIdentifier == nil || requestTitle == nil || requestBody == nil || requestActivationTarget == nil)
    {
        return -1;
    }

    UNUserNotificationCenter *center = TapalNotificationCenter();
    if (center == nil)
    {
        return -1;
    }

    UNMutableNotificationContent *content = [[UNMutableNotificationContent alloc] init];
    content.title = requestTitle;
    content.body = requestBody;
    content.sound = [UNNotificationSound defaultSound];
    if (TapalIsKnownActivationTarget(requestActivationTarget))
    {
        content.categoryIdentifier = TapalCategoryIdentifier(requestActivationTarget);
        content.userInfo = @{ TapalActivationTargetKey: requestActivationTarget };
    }
    UNNotificationRequest *request = [UNNotificationRequest
        requestWithIdentifier:requestIdentifier
        content:content
        trigger:nil];

    __block int result = -1;
    dispatch_semaphore_t semaphore = dispatch_semaphore_create(0);
    [center addNotificationRequest:request withCompletionHandler:^(NSError *error) {
        result = error == nil ? 0 : -1;
        dispatch_semaphore_signal(semaphore);
    }];

    return TapalWait(semaphore) == 0 ? result : -2;
}

__attribute__((visibility("default")))
int tapal_notifications_schedule(
    const char *identifier,
    const char *title,
    const char *body,
    const char *activationTarget,
    long long deliverAtUnixMilliseconds)
{
    if (identifier == NULL || title == NULL || body == NULL || activationTarget == NULL)
    {
        return -1;
    }

    NSString *requestIdentifier = [NSString stringWithUTF8String:identifier];
    NSString *requestTitle = [NSString stringWithUTF8String:title];
    NSString *requestBody = [NSString stringWithUTF8String:body];
    NSString *requestActivationTarget = [NSString stringWithUTF8String:activationTarget];
    if (requestIdentifier.length == 0 || requestTitle == nil || requestBody == nil || requestActivationTarget == nil)
    {
        return -1;
    }

    NSTimeInterval deliverAtUnixSeconds = ((NSTimeInterval)deliverAtUnixMilliseconds) / 1000.0;
    NSTimeInterval interval = deliverAtUnixSeconds - [[NSDate date] timeIntervalSince1970];
    if (interval < 1.0)
    {
        return -1;
    }

    UNUserNotificationCenter *center = TapalNotificationCenter();
    if (center == nil)
    {
        return -1;
    }

    UNMutableNotificationContent *content = [[UNMutableNotificationContent alloc] init];
    content.title = requestTitle;
    content.body = requestBody;
    content.sound = [UNNotificationSound defaultSound];
    if (TapalIsKnownActivationTarget(requestActivationTarget))
    {
        content.categoryIdentifier = TapalCategoryIdentifier(requestActivationTarget);
        content.userInfo = @{ TapalActivationTargetKey: requestActivationTarget };
    }

    UNTimeIntervalNotificationTrigger *trigger = [UNTimeIntervalNotificationTrigger
        triggerWithTimeInterval:interval
        repeats:NO];
    UNNotificationRequest *request = [UNNotificationRequest
        requestWithIdentifier:requestIdentifier
        content:content
        trigger:trigger];

    __block int result = -1;
    dispatch_semaphore_t semaphore = dispatch_semaphore_create(0);
    [center addNotificationRequest:request withCompletionHandler:^(NSError *error) {
        result = error == nil ? 0 : -1;
        dispatch_semaphore_signal(semaphore);
    }];

    return TapalWait(semaphore) == 0 ? result : -2;
}

__attribute__((visibility("default")))
int tapal_notifications_remove_pending_with_prefix(const char *identifierPrefix)
{
    if (identifierPrefix == NULL)
    {
        return -1;
    }

    NSString *prefix = [NSString stringWithUTF8String:identifierPrefix];
    if (prefix.length == 0)
    {
        return -1;
    }

    UNUserNotificationCenter *center = TapalNotificationCenter();
    if (center == nil)
    {
        return -1;
    }

    __block int removedCount = -1;
    dispatch_semaphore_t semaphore = dispatch_semaphore_create(0);
    [center getPendingNotificationRequestsWithCompletionHandler:^(NSArray<UNNotificationRequest *> *requests) {
        NSMutableArray<NSString *> *identifiers = [NSMutableArray array];
        for (UNNotificationRequest *request in requests)
        {
            if ([request.identifier hasPrefix:prefix])
            {
                [identifiers addObject:request.identifier];
            }
        }

        if (identifiers.count > 0)
        {
            [center removePendingNotificationRequestsWithIdentifiers:identifiers];
        }
        removedCount = (int)identifiers.count;
        dispatch_semaphore_signal(semaphore);
    }];

    return TapalWait(semaphore) == 0 ? removedCount : -2;
}

__attribute__((visibility("default")))
int tapal_notifications_set_badge_count(long badgeCount)
{
    UNUserNotificationCenter *center = TapalNotificationCenter();
    if (center == nil)
    {
        return -1;
    }

    if (badgeCount < 0)
    {
        badgeCount = 0;
    }

    __block int result = -1;
    dispatch_semaphore_t semaphore = dispatch_semaphore_create(0);
    [center setBadgeCount:badgeCount withCompletionHandler:^(NSError *error) {
        result = error == nil ? 0 : -1;
        dispatch_semaphore_signal(semaphore);
    }];

    return TapalWait(semaphore) == 0 ? result : -2;
}
