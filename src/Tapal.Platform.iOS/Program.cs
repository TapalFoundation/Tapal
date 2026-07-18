using UIKit;

namespace Tapal.Platform.iOS;

public static class Program
{
    public static void Main(string[] args) =>
        UIApplication.Main(args, null, typeof(AppDelegate));
}
