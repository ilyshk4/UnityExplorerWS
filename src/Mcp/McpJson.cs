using System;
using System.Collections.Generic;
using System.Globalization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace UnityExplorer.Mcp;

/// <summary>
/// Small helpers over Newtonsoft.Json's DOM. Parsing and serialization are done by Newtonsoft
/// (shipped next to the UnityExplorer DLL), this only avoids repeating token-type checks.
/// </summary>
internal static class McpJson
{
    public static JToken Null => JValue.CreateNull();

    public static string Compose(JToken token)
        => token == null ? "null" : token.ToString(Formatting.None);

    public static string Compose(JToken token, bool pretty)
        => token == null ? "null" : token.ToString(pretty ? Formatting.Indented : Formatting.None);

    public static JToken Get(JObject obj, string key)
        => obj != null && obj.TryGetValue(key, out JToken token) && token.Type != JTokenType.Undefined ? token : null;

    public static JObject Object(JToken token) => token as JObject;

    public static JArray Array(JToken token) => token as JArray;

    public static string Str(JObject obj, string key, string fallback = null)
    {
        JToken token = Get(obj, key);

        if (token == null || token.Type == JTokenType.Null)
            return fallback;

        return token.Type == JTokenType.String ? token.Value<string>() : token.ToString();
    }

    public static bool Bool(JObject obj, string key, bool fallback = false)
    {
        JToken token = Get(obj, key);

        if (token == null || token.Type == JTokenType.Null)
            return fallback;

        switch (token.Type)
        {
            case JTokenType.Boolean:
                return token.Value<bool>();

            case JTokenType.Integer:
            case JTokenType.Float:
                return token.Value<double>() != 0;

            case JTokenType.String:
                string text = token.Value<string>();
                return string.Equals(text, "true", StringComparison.OrdinalIgnoreCase) || text == "1";

            default:
                return fallback;
        }
    }

    public static int Int(JObject obj, string key, int fallback = 0)
    {
        JToken token = Get(obj, key);

        if (token == null || token.Type == JTokenType.Null)
            return fallback;

        if (token.Type == JTokenType.Integer || token.Type == JTokenType.Float)
            return token.Value<int>();

        if (token.Type == JTokenType.String &&
            int.TryParse(token.Value<string>(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            return parsed;

        return fallback;
    }

    public static double Num(JObject obj, string key, double fallback = 0)
    {
        JToken token = Get(obj, key);

        if (token == null || token.Type == JTokenType.Null)
            return fallback;

        if (token.Type == JTokenType.Integer || token.Type == JTokenType.Float)
            return token.Value<double>();

        if (token.Type == JTokenType.String &&
            double.TryParse(token.Value<string>(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
            return parsed;

        return fallback;
    }

    /// <summary>
    /// Assigns a value, keeping JSON nulls as explicit nulls (Newtonsoft drops the property otherwise).
    /// </summary>
    public static void Set(JObject obj, string key, object value)
    {
        if (value == null)
        {
            obj[key] = Null;
            return;
        }

        obj[key] = value is JToken token ? token : JToken.FromObject(value);
    }

    public static JArray NewArray() => new();

    public static JObject NewObject() => new();
}
