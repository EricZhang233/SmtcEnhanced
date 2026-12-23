using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using YamlDotNet.Serialization;

internal static class Text
{
    private static readonly Dictionary<string, Dictionary<string, string>> Languages =
        new DeserializerBuilder().Build().Deserialize<Dictionary<string, Dictionary<string, string>>>(
            Encoding.UTF8.GetString(Program.ReadResource("text.yaml")));

    internal static string CurrentLanguage =>
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh" ? "Zh-CN" : "EN";

    internal static string T(string key)
    {
        Dictionary<string, string> strings;
        string value;
        if (Languages.TryGetValue(CurrentLanguage, out strings) && strings.TryGetValue(key, out value)
            && !String.IsNullOrWhiteSpace(value)) return value;
        if (Languages.TryGetValue("EN", out strings) && strings.TryGetValue(key, out value)
            && !String.IsNullOrWhiteSpace(value)) return value;
        Program.Log("Missing translation: " + key);
        return key;
    }

    internal static string F(string key, params object[] args) { return String.Format(T(key), args); }
}
