namespace TunarrMcp.Server.Tools;

/// <summary>
/// Finds a thing by the name people say. An exact name (ignoring case) wins. Failing that, people drop punctuation
/// and spacing ("animation station jr" for "Animation Station Jr.", "sam o rama" for "Sam-O-Rama"), so only letters
/// and digits are compared, and only a single match counts.
/// </summary>
internal static class NameMatch
{
    public static T? Find<T>(IReadOnlyCollection<T> items, Func<T, string> name, string query)
        where T : class
    {
        var trimmed = query.Trim();
        var exact = items.FirstOrDefault(i => string.Equals(name(i).Trim(), trimmed, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
            return exact;

        var wanted = LettersAndDigits(trimmed);
        if (wanted.Length == 0)
            return null;

        var loose = items.Where(i => LettersAndDigits(name(i)) == wanted).Take(2).ToArray();
        return loose.Length == 1 ? loose[0] : null;
    }

    private static string LettersAndDigits(string text) =>
        string.Concat(text.Where(char.IsLetterOrDigit)).ToUpperInvariant();
}
