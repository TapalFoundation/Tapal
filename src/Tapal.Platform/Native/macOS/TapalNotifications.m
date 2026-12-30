#import <Foundation/Foundation.h>
#import <UserNotifications/UserNotifications.h>

static const long TapalNotificationTimeoutNanoseconds = 10L * NSEC_PER_SEC;
static NSString *const TapalActivationTargetKey = @"tapalActivationTarget";
static NSString *const TapalScheduleAttemptKey = @"tapalScheduleAttempt";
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
        @"tasks",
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
    if ([target isEqualToString:@"tasks"])
    {
        return @"Open Tasks";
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

static BOOL TapalIsSafeScheduleAttempt(NSString *attemptId)
{
    if (attemptId.length != 32)
    {
        return NO;
    }

    NSCharacterSet *invalid = [[NSCharacterSet
        characterSetWithCharactersInString:@"0123456789abcdef"] invertedSet];
    return [attemptId rangeOfCharacterFromSet:invalid].location == NSNotFound;
}

static BOOL TapalIsSafeScheduledIdentifier(NSString *identifier)
{
    if (identifier.length == 0 || identifier.length > 128)
    {
        return NO;
    }

    NSCharacterSet *invalid = [[NSCharacterSet
        characterSetWithCharactersInString:
            @"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789._-"] invertedSet];
    return [identifier rangeOfCharacterFromSet:invalid].location == NSNotFound;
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

static BOOL TapalIsSafeImportedSoundName(NSString *name)
{
    if (name.length != 51 || ![name hasPrefix:@"tapal-imported-"] || ![name hasSuffix:@".wav"])
        return NO;
    for (NSUInteger index = 15; index < 47; index++)
    {
        unichar character = [name characterAtIndex:index];
        if (!((character >= '0' && character <= '9') ||
              (character >= 'a' && character <= 'f')))
            return NO;
    }
    return YES;
}

static UNNotificationSound *TapalSoundForSelection(int mode, const char *soundName, BOOL *valid)
{
    *valid = NO;
    if (mode == 0 && soundName == NULL)
    {
        *valid = YES;
        return [UNNotificationSound defaultSound];
    }
    if (mode == 2 && soundName == NULL)
    {
        *valid = YES;
        return nil;
    }
    if (mode == 1 && soundName == NULL)
    {
        if ([[NSBundle mainBundle] pathForResource:@"tapal-soft" ofType:@"wav"] == nil)
            return nil;
        *valid = YES;
        return [UNNotificationSound soundNamed:@"tapal-soft.wav"];
    }
    if (mode != 3 || soundName == NULL)
        return nil;
    NSString *name = [NSString stringWithUTF8String:soundName];
    if (!TapalIsSafeImportedSoundName(name))
        return nil;
    NSURL *library = [[NSFileManager defaultManager]
        URLsForDirectory:NSLibraryDirectory inDomains:NSUserDomainMask].firstObject;
    if (library == nil)
        return nil;
    NSURL *soundURL = [[library URLByAppendingPathComponent:@"Sounds" isDirectory:YES]
        URLByAppendingPathComponent:name isDirectory:NO];
    BOOL directory = NO;
    if (![[NSFileManager defaultManager] fileExistsAtPath:soundURL.path isDirectory:&directory] || directory)
        return nil;
    *valid = YES;
    return [UNNotificationSound soundNamed:name];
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
int tapal_notifications_schedule_with_attempt(
    const char *identifier,
    const char *attemptId,
    const char *title,
    const char *body,
    const char *activationTarget,
    long long deliverAtUnixMilliseconds)
{
    if (identifier == NULL || attemptId == NULL || title == NULL || body == NULL ||
        activationTarget == NULL)
    {
        return -1;
    }

    NSString *requestIdentifier = [NSString stringWithUTF8String:identifier];
    NSString *requestAttemptId = [NSString stringWithUTF8String:attemptId];
    NSString *requestTitle = [NSString stringWithUTF8String:title];
    NSString *requestBody = [NSString stringWithUTF8String:body];
    NSString *requestActivationTarget = [NSString stringWithUTF8String:activationTarget];
    if (!TapalIsSafeScheduledIdentifier(requestIdentifier) ||
        !TapalIsSafeScheduleAttempt(requestAttemptId) ||
        requestTitle == nil || requestBody == nil || requestActivationTarget == nil)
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
    NSMutableDictionary<NSString *, id> *userInfo = [NSMutableDictionary dictionaryWithObject:
        requestAttemptId forKey:TapalScheduleAttemptKey];
    if (TapalIsKnownActivationTarget(requestActivationTarget))
    {
        content.categoryIdentifier = TapalCategoryIdentifier(requestActivationTarget);
        userInfo[TapalActivationTargetKey] = requestActivationTarget;
    }
    content.userInfo = userInfo;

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
int tapal_notifications_deliver_with_sound_v1(
    const char *identifier,
    const char *title,
    const char *body,
    const char *activationTarget,
    int soundMode,
    const char *soundName)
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
    BOOL soundValid = NO;
    UNNotificationSound *sound = TapalSoundForSelection(soundMode, soundName, &soundValid);
    if (!soundValid)
        return -1;
    content.sound = sound;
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
int tapal_notifications_schedule_with_sound_v1(
    const char *identifier,
    const char *title,
    const char *body,
    const char *activationTarget,
    long long deliverAtUnixMilliseconds,
    int soundMode,
    const char *soundName)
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
    BOOL soundValid = NO;
    UNNotificationSound *sound = TapalSoundForSelection(soundMode, soundName, &soundValid);
    if (!soundValid)
        return -1;
    content.sound = sound;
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
int tapal_notifications_schedule_with_attempt_and_sound_v1(
    const char *identifier,
    const char *attemptId,
    const char *title,
    const char *body,
    const char *activationTarget,
    long long deliverAtUnixMilliseconds,
    int soundMode,
    const char *soundName)
{
    if (identifier == NULL || attemptId == NULL || title == NULL || body == NULL ||
        activationTarget == NULL)
    {
        return -1;
    }

    NSString *requestIdentifier = [NSString stringWithUTF8String:identifier];
    NSString *requestAttemptId = [NSString stringWithUTF8String:attemptId];
    NSString *requestTitle = [NSString stringWithUTF8String:title];
    NSString *requestBody = [NSString stringWithUTF8String:body];
    NSString *requestActivationTarget = [NSString stringWithUTF8String:activationTarget];
    if (!TapalIsSafeScheduledIdentifier(requestIdentifier) ||
        !TapalIsSafeScheduleAttempt(requestAttemptId) ||
        requestTitle == nil || requestBody == nil || requestActivationTarget == nil)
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
    BOOL soundValid = NO;
    UNNotificationSound *sound = TapalSoundForSelection(soundMode, soundName, &soundValid);
    if (!soundValid)
        return -1;
    content.sound = sound;
    NSMutableDictionary<NSString *, id> *userInfo = [NSMutableDictionary dictionaryWithObject:
        requestAttemptId forKey:TapalScheduleAttemptKey];
    if (TapalIsKnownActivationTarget(requestActivationTarget))
    {
        content.categoryIdentifier = TapalCategoryIdentifier(requestActivationTarget);
        userInfo[TapalActivationTargetKey] = requestActivationTarget;
    }
    content.userInfo = userInfo;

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
int tapal_notifications_probe_schedule_with_attempt(
    const char *identifier,
    const char *attemptId)
{
    if (identifier == NULL || attemptId == NULL)
    {
        return -1;
    }

    NSString *requestIdentifier = [NSString stringWithUTF8String:identifier];
    NSString *requestAttemptId = [NSString stringWithUTF8String:attemptId];
    if (!TapalIsSafeScheduledIdentifier(requestIdentifier) ||
        !TapalIsSafeScheduleAttempt(requestAttemptId))
    {
        return -1;
    }

    UNUserNotificationCenter *center = TapalNotificationCenter();
    if (center == nil)
    {
        return -1;
    }

    __block BOOL pendingMatch = NO;
    dispatch_semaphore_t pendingSemaphore = dispatch_semaphore_create(0);
    [center getPendingNotificationRequestsWithCompletionHandler:^(NSArray<UNNotificationRequest *> *requests) {
        for (UNNotificationRequest *request in requests)
        {
            if ([request.identifier isEqualToString:requestIdentifier] &&
                [request.content.userInfo[TapalScheduleAttemptKey] isEqualToString:requestAttemptId])
            {
                pendingMatch = YES;
                break;
            }
        }
        dispatch_semaphore_signal(pendingSemaphore);
    }];
    if (TapalWait(pendingSemaphore) != 0)
    {
        return -2;
    }
    if (pendingMatch)
    {
        return 1;
    }

    __block BOOL deliveredMatch = NO;
    dispatch_semaphore_t deliveredSemaphore = dispatch_semaphore_create(0);
    [center getDeliveredNotificationsWithCompletionHandler:^(NSArray<UNNotification *> *notifications) {
        for (UNNotification *notification in notifications)
        {
            UNNotificationRequest *request = notification.request;
            if ([request.identifier isEqualToString:requestIdentifier] &&
                [request.content.userInfo[TapalScheduleAttemptKey] isEqualToString:requestAttemptId])
            {
                deliveredMatch = YES;
                break;
            }
        }
        dispatch_semaphore_signal(deliveredSemaphore);
    }];
    if (TapalWait(deliveredSemaphore) != 0)
    {
        return -2;
    }
    return deliveredMatch ? 2 : 0;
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
