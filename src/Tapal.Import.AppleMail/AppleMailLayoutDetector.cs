namespace Tapal.Import.AppleMail;

public sealed class AppleMailLayoutDetector
{
    public AppleMailLayout? Detect(string? homeDirectory = null)
    {
        var home = homeDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var mailRoot = Path.Combine(home, "Library", "Mail");
        if (!Directory.Exists(mailRoot))
        {
            return null;
        }

        return Directory.EnumerateDirectories(mailRoot, "V*")
            .Select(directory => new
            {
                Directory = directory,
                Version = int.TryParse(Path.GetFileName(directory)[1..], out var version) ? version : -1
            })
            .Where(item => item.Version >= 0)
            .OrderByDescending(item => item.Version)
            .Select(item => new AppleMailLayout(
                item.Directory,
                item.Version,
                File.Exists(Path.Combine(item.Directory, "MailData", "Envelope Index"))
                    ? Path.Combine(item.Directory, "MailData", "Envelope Index")
                    : null))
            .FirstOrDefault();
    }
}
