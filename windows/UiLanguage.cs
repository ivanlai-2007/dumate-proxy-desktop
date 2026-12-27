using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security;
using System.Web.Script.Serialization;
using Microsoft.Win32;

internal static class UiLanguage
{
    private const string PreferencePath = @"Software\DuMateProxyDesktop";
    private const string PreferenceName = "DisplayLanguage";
    internal static readonly string[] Names = { "English", "简体中文", "繁體中文" };
    private static readonly string[] Codes = { "en", "zh-Hans", "zh-Hant" };
    private static readonly Dictionary<string, string[]> Strings = ReadStrings();

    private static Dictionary<string, string[]> ReadStrings()
    {
        using (var stream = typeof(UiLanguage).Assembly.GetManifestResourceStream("DuMateProxyDesktop.Strings"))
        using (var reader = new StreamReader(stream))
            return new JavaScriptSerializer().Deserialize<Dictionary<string, string[]>>(reader.ReadToEnd());
    }

    internal static string Text(string key, int language)
    {
        return Strings[key][language];
    }

    internal static bool Contains(string key)
    {
        return Strings.ContainsKey(key);
    }

    internal static int Default()
    {
        try
        {
            using (var settings = Registry.CurrentUser.OpenSubKey(PreferencePath))
            {
                var choice = settings == null ? null : settings.GetValue(PreferenceName) as string;
                int index = Array.IndexOf(Codes, choice);
                if (index >= 0) return index;
            }
        }
        catch (IOException) {}
        catch (UnauthorizedAccessException) {}
        catch (SecurityException) {}

        string system = CultureInfo.CurrentUICulture.Name;
        if (!system.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) return 0;
        if (system.IndexOf("Hant", StringComparison.OrdinalIgnoreCase) >= 0 ||
            system.EndsWith("-TW", StringComparison.OrdinalIgnoreCase) ||
            system.EndsWith("-HK", StringComparison.OrdinalIgnoreCase) ||
            system.EndsWith("-MO", StringComparison.OrdinalIgnoreCase)) return 2;
        return 1;
    }

    internal static void Save(int language)
    {
        try
        {
            using (var settings = Registry.CurrentUser.CreateSubKey(PreferencePath))
                if (settings != null) settings.SetValue(PreferenceName, Codes[language], RegistryValueKind.String);
        }
        catch (IOException) {}
        catch (UnauthorizedAccessException) {}
        catch (SecurityException) {}
    }
}
