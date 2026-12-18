using System.Globalization;

namespace SDWModFixes;

// Linked into the UI plugins so they also work with older Shared assemblies.
// The launcher starts a new game process for each session.
internal static class UiText
{
    private static readonly string Language = Resolve();

    public static bool IsEnglish => Language == "en";

    public static string Pick(string simplified, string traditional, string english) =>
        Language switch { "zh_Hans" => simplified, "zh_Hant" => traditional, _ => english };

    private static string Resolve()
    {
        if (AppContext.GetData("ReSDW.Language") is string code && code is "en" or "zh_Hans" or "zh_Hant")
            return code;

        var culture = CultureInfo.CurrentUICulture;
        if (culture.TwoLetterISOLanguageName != "zh") return "en";
        foreach (var part in culture.Name.Split('-').Skip(1))
        {
            if (part.Length == 1 || part == "Hans") break;
            if (part is "Hant" or "HK" or "TW" or "MO") return "zh_Hant";
        }
        return "zh_Hans";
    }
}
