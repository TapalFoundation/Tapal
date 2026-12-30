#include <dlfcn.h>
#include <stdio.h>
#include <stdlib.h>

typedef int (*tapal_no_argument_function)(void);
typedef void (*tapal_activation_callback)(const char *target);
typedef int (*tapal_set_activation_callback_function)(tapal_activation_callback callback);

static void notification_activated(const char *target)
{
    (void)target;
}

static void *require_symbol(void *library, const char *name)
{
    void *symbol = dlsym(library, name);
    if (symbol == NULL)
    {
        fprintf(stderr, "Missing notification bridge symbol: %s\n", name);
        exit(1);
    }

    return symbol;
}

int main(int argc, char **argv)
{
    if (argc != 2)
    {
        fprintf(stderr, "Usage: %s <libTapalNotifications.dylib>\n", argv[0]);
        return 2;
    }

    void *library = dlopen(argv[1], RTLD_NOW | RTLD_LOCAL);
    if (library == NULL)
    {
        fprintf(stderr, "Could not load notification bridge.\n");
        return 1;
    }

    tapal_no_argument_function initialize =
        (tapal_no_argument_function)require_symbol(library, "tapal_notifications_initialize");
    tapal_no_argument_function authorization_status =
        (tapal_no_argument_function)require_symbol(library, "tapal_notifications_get_authorization_status");
    require_symbol(library, "tapal_notifications_request_authorization");
    require_symbol(library, "tapal_notifications_deliver");
    require_symbol(library, "tapal_notifications_schedule");
    require_symbol(library, "tapal_notifications_remove_pending_with_prefix");
    require_symbol(library, "tapal_notifications_set_badge_count");
    tapal_set_activation_callback_function set_activation_callback =
        (tapal_set_activation_callback_function)require_symbol(
            library,
            "tapal_notifications_set_activation_callback");

    if (initialize() != 0)
    {
        fprintf(stderr, "Notification bridge initialization failed.\n");
        dlclose(library);
        return 1;
    }

    if (set_activation_callback(notification_activated) != 0)
    {
        fprintf(stderr, "Notification activation callback registration failed.\n");
        dlclose(library);
        return 1;
    }

    int status = authorization_status();
    if (status < 0 || status > 4)
    {
        fprintf(stderr, "Notification authorization status is invalid: %d\n", status);
        dlclose(library);
        return 1;
    }

    printf("Tapal native notification bridge ready; authorization status=%d\n", status);
    dlclose(library);
    return 0;
}
