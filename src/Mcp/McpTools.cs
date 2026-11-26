using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using Mono.CSharp;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityExplorer.CSConsole;
using UnityExplorer.Inspectors;

namespace UnityExplorer.Mcp;

/// <summary>
/// The tool surface exposed over MCP. Every implementation runs on the Unity main thread
/// (McpServer.OnMainThread) because it touches UnityEngine objects.
/// </summary>
internal static class McpTools
{
    private const int MaxLogs = 2000;

    private sealed class LogEntry
    {
        public DateTime Time;
        public LogType Type;
        public string Message;
        public string Stack;
    }

    private static readonly List<LogEntry> logBuffer = new();
    private static readonly Dictionary<int, WeakReference> objects = new();
    private static readonly Dictionary<string, Type> typeCache = new(StringComparer.OrdinalIgnoreCase);
    private static ConsoleScriptEvaluator evaluator;

    private static readonly string[] DefaultUsings =
    {
        "System",
        "System.Linq",
        "System.Text",
        "System.Collections",
        "System.Collections.Generic",
        "System.Reflection",
        "UnityEngine",
        "UnityEngine.SceneManagement",
        "UniverseLib",
        "UnityExplorer"
    };

    #region registration

    public static JArray Describe()
    {
        JArray tools = new()
        {
            Tool("game_status",
                "Current game/session state: Unity version, product, active scene, loaded scenes, time scale, resolution.",
                new JObject()),
            Tool("scene_hierarchy",
                "Hierarchy of loaded scenes. Nodes carry an 'id' usable with inspect_object.",
                new JObject
                {
                    ["depth"] = Prop("integer", "How many child levels to walk (default 4)."),
                    ["limit"] = Prop("integer", "Maximum number of nodes to return (default 400)."),
                    ["scene"] = Prop("string", "Only scenes whose name contains this text."),
                    ["components"] = Prop("boolean", "Include component type names per node (default true).")
                }),
            Tool("find_objects",
                "Find live scene objects by name substring, component/type name, and/or tag. Returns ids for inspect_object.",
                new JObject
                {
                    ["name"] = Prop("string", "Case-insensitive substring of the GameObject name."),
                    ["type"] = Prop("string", "Component or type name, e.g. 'Rigidbody' or 'UnityEngine.Camera'."),
                    ["tag"] = Prop("string", "Exact tag to match."),
                    ["limit"] = Prop("integer", "Maximum results (default 50)."),
                    ["includeExplorer"] = Prop("boolean", "Include UnityExplorer's own UI objects (default false).")
                }),
            Tool("inspect_object",
                "Fields and properties of an object (instance id from scene_hierarchy/find_objects), including a GameObject's components.",
                new JObject
                {
                    ["id"] = Prop("integer", "Instance id returned by scene_hierarchy/find_objects."),
                    ["maxMembers"] = Prop("integer", "Maximum members to list (default 250).")
                },
                "id"),
            Tool("console_logs",
                "Recent Unity log messages captured since the game started.",
                new JObject
                {
                    ["limit"] = Prop("integer", "How many entries, newest first (default 50)."),
                    ["level"] = Prop("string", "'all', 'log', 'warning' or 'error'."),
                    ["clear"] = Prop("boolean", "Clear the buffer after reading.")
                }),
            Tool("eval_csharp",
                "Compile and run C# inside the game (UnityExplorer's C# console). REPL statements return a value; class/using declarations compile. Requires unsafe tools.",
                new JObject
                {
                    ["code"] = Prop("string", "C# source to compile and run."),
                    ["reset"] = Prop("boolean", "Recreate the evaluator first (drops previously defined variables/classes).")
                },
                "code"),
            Tool("set_member",
                "Assign a field or property on an object (type-checked). Returns the previous and new value. Requires unsafe tools.",
                new JObject
                {
                    ["id"] = Prop("integer", "Instance id from scene_hierarchy/find_objects."),
                    ["member"] = Prop("string", "Field or property name (see inspect_object)."),
                    ["value"] = Prop("string", "Value: number, string, boolean, enum name, [x,y,z] for vectors/colors, or an object id for references.")
                },
                "id", "member", "value"),
            Tool("call_method",
                "Invoke a method on an object. Arguments are coerced to the parameter types. Requires unsafe tools.",
                new JObject
                {
                    ["id"] = Prop("integer", "Instance id from scene_hierarchy/find_objects."),
                    ["method"] = Prop("string", "Method name."),
                    ["args"] = Prop("array", "Positional arguments (may be omitted).")
                },
                "id", "method"),
            Tool("set_active",
                "Enable or disable a GameObject. Returns the resulting active state. Requires unsafe tools.",
                new JObject
                {
                    ["id"] = Prop("integer", "GameObject or component instance id."),
                    ["active"] = Prop("boolean", "Desired active state.")
                },
                "id", "active"),
            Tool("time_scale",
                "Read or set Time.timeScale (0 pauses the game).",
                new JObject
                {
                    ["value"] = Prop("number", "New time scale; omit to only read it.")
                }),
            Tool("open_inspector",
                "Open UnityExplorer's inspector tab on an object, so a human can see what the agent is looking at.",
                new JObject
                {
                    ["id"] = Prop("integer", "Instance id from scene_hierarchy/find_objects.")
                },
                "id"),
            Tool("inspect_type",
                "Static fields and properties of a type (UnityEngine.Camera, UnityEngine.Time, game types, ...).",
                new JObject
                {
                    ["type"] = Prop("string", "Type name, short or full."),
                    ["maxMembers"] = Prop("integer", "Maximum members to list (default 250).")
                },
                "type"),
            Tool("screenshot",
                "Capture the game view as a PNG image (returned as MCP image content, downscaled to maxWidth).",
                new JObject
                {
                    ["maxWidth"] = Prop("integer", "Output width in pixels (default 1280, max 3840).")
                })
        };

        return tools;
    }

    private static JObject Tool(string name, string description, JObject properties, params string[] required)
        => new()
        {
            ["name"] = name,
            ["description"] = description,
            ["inputSchema"] = new JObject
            {
                ["type"] = "object",
                ["properties"] = properties,
                ["required"] = new JArray(required)
            }
        };

    private static JObject Prop(string type, string description)
        => new()
        {
            ["type"] = type,
            ["description"] = description
        };

    public static JObject Call(JObject parameters)
    {
        string name = McpJson.Str(parameters, "name", "");
        JObject arguments = McpJson.Object(McpJson.Get(parameters, "arguments"));

        if (string.IsNullOrEmpty(name))
            return ErrorResult("missing tool name");

        try
        {
            JToken data = Dispatch(name, arguments);

            // A JArray means the tool built the MCP content blocks itself (e.g. an image).
            if (data is JArray blocks)
            {
                return new JObject
                {
                    ["content"] = blocks,
                    ["isError"] = false
                };
            }

            string text = McpJson.Compose(data);

            if (text.Length > McpServer.MaxResultChars)
            {
                // Keep the reply parseable: cutting the JSON string mid-value would leave the
                // caller with invalid JSON, so hand back a wrapper with a preview instead.
                int limit = McpServer.MaxResultChars;

                text = McpJson.Compose(new JObject
                {
                    ["truncated"] = true,
                    ["limitChars"] = limit,
                    ["hint"] = "Result exceeded maxResultChars. Ask for less: lower limit/depth/maxMembers.",
                    ["preview"] = text.Substring(0, limit)
                });
            }

            return new JObject
            {
                ["content"] = new JArray
                {
                    new JObject
                    {
                        ["type"] = "text",
                        ["text"] = text
                    }
                },
                ["isError"] = false
            };
        }
        catch (Exception ex)
        {
            // Never touch UnityExplorer's log panel from this (HTTP) thread: it drives UGUI,
            // which must stay on the main thread. Queue the warning through the main-thread pump.
            McpServer.PostLog($"[MCP] tool '{name}' failed: {ex.Message}");
            return ErrorResult(ex.Message);
        }
    }

    private static JObject ErrorResult(string message)
        => new()
        {
            ["content"] = new JArray
            {
                new JObject
                {
                    ["type"] = "text",
                    ["text"] = "ERROR: " + message
                }
            },
            ["isError"] = true
        };

    private static JToken Dispatch(string name, JObject arguments)
    {
        switch (name)
        {
            case "game_status":
                return (JToken)McpServer.OnMainThread(() => GameStatus(), 10000);

            case "scene_hierarchy":
                return (JToken)McpServer.OnMainThread(() => SceneHierarchy(arguments), 20000);

            case "find_objects":
                return (JToken)McpServer.OnMainThread(() => FindObjects(arguments), 20000);

            case "inspect_object":
                return (JToken)McpServer.OnMainThread(() => InspectObject(arguments), 20000);

            case "console_logs":
                return (JToken)McpServer.OnMainThread(() => ConsoleLogs(arguments), 10000);

            case "eval_csharp":
                return (JToken)McpServer.OnMainThread(() => EvalCSharp(arguments), 120000);

            case "set_member":
                return (JToken)McpServer.OnMainThread(() => SetMember(arguments), 20000);

            case "call_method":
                return (JToken)McpServer.OnMainThread(() => CallMethod(arguments), 30000);

            case "set_active":
                return (JToken)McpServer.OnMainThread(() => SetActive(arguments), 20000);

            case "time_scale":
                return (JToken)McpServer.OnMainThread(() => TimeScale(arguments), 10000);

            case "open_inspector":
                return (JToken)McpServer.OnMainThread(() => OpenInspector(arguments), 20000);

            case "inspect_type":
                return (JToken)McpServer.OnMainThread(() => InspectType(arguments), 20000);

            case "screenshot":
                return (JToken)McpServer.OnMainThread(() => Screenshot(arguments), 30000);

            default:
                throw new Exception("unknown tool: " + name);
        }
    }

    #endregion

    #region logging

    internal static void OnUnityLog(string condition, string stackTrace, LogType type)
    {
        lock (logBuffer)
        {
            logBuffer.Add(new LogEntry
            {
                Time = DateTime.Now,
                Type = type,
                Message = condition,
                Stack = stackTrace
            });

            if (logBuffer.Count > MaxLogs)
                logBuffer.RemoveRange(0, logBuffer.Count - MaxLogs);
        }
    }

    private static JObject ConsoleLogs(JObject args)
    {
        int limit = Clamp(McpJson.Int(args, "limit", 50), 1, 500);
        string level = (McpJson.Str(args, "level", "all") ?? "all").ToLowerInvariant();
        bool clear = McpJson.Bool(args, "clear", false);

        JArray entries = new();

        lock (logBuffer)
        {
            for (int i = logBuffer.Count - 1; i >= 0 && entries.Count < limit; i--)
            {
                LogEntry entry = logBuffer[i];

                if (!MatchesLevel(entry.Type, level))
                    continue;

                entries.Add(new JObject
                {
                    ["time"] = entry.Time.ToString("HH:mm:ss.fff"),
                    ["level"] = entry.Type.ToString(),
                    ["message"] = Trim(entry.Message, 4000),
                    ["stack"] = Trim(entry.Stack, 4000)
                });
            }

            if (clear)
                logBuffer.Clear();
        }

        return new JObject
        {
            ["count"] = entries.Count,
            ["entries"] = entries
        };
    }

    private static bool MatchesLevel(LogType type, string level)
    {
        switch (level)
        {
            case "error":
                return type == LogType.Error || type == LogType.Exception || type == LogType.Assert;

            case "warning":
            case "warn":
                return type == LogType.Warning;

            case "log":
            case "info":
                return type == LogType.Log;

            default:
                return true;
        }
    }

    #endregion

    #region game_status

    private static JObject GameStatus()
    {
        JArray scenes = new();

        for (int i = 0; i < SceneManager.sceneCount; i++)
        {
            Scene scene = SceneManager.GetSceneAt(i);

            if (!scene.isLoaded)
                continue;

            scenes.Add(new JObject
            {
                ["name"] = scene.name,
                ["path"] = scene.path,
                ["rootCount"] = scene.rootCount
            });
        }

        return new JObject
        {
            ["unityVersion"] = Application.unityVersion,
            ["platform"] = Application.platform.ToString(),
            ["productName"] = Application.productName,
            ["gameVersion"] = Application.version,
            ["explorerVersion"] = ExplorerCore.VERSION,
            ["activeScene"] = SceneManager.GetActiveScene().name,
            ["scenes"] = scenes,
            ["timeScale"] = Time.timeScale,
            ["frame"] = Time.frameCount,
            ["resolution"] = $"{Screen.width}x{Screen.height}",
            ["unsafeTools"] = McpServer.UnsafeEnabled
        };
    }

    #endregion

    #region scene / objects

    private static JObject SceneHierarchy(JObject args)
    {
        int depth = Clamp(McpJson.Int(args, "depth", 4), 0, 15);
        int limit = Clamp(McpJson.Int(args, "limit", 400), 1, 5000);
        bool withComponents = McpJson.Bool(args, "components", true);
        string sceneFilter = McpJson.Str(args, "scene");

        int budget = limit;
        JArray scenes = new();

        for (int i = 0; i < SceneManager.sceneCount; i++)
        {
            Scene scene = SceneManager.GetSceneAt(i);

            if (!scene.isLoaded)
                continue;

            if (!string.IsNullOrEmpty(sceneFilter) &&
                scene.name.IndexOf(sceneFilter, StringComparison.OrdinalIgnoreCase) < 0)
                continue;

            JArray roots = new();

            try
            {
                foreach (GameObject root in RuntimeHelper.GetRootGameObjects(scene))
                {
                    if (budget <= 0)
                        break;

                    roots.Add(Node(root, depth, ref budget, withComponents));
                }
            }
            catch (Exception ex)
            {
                roots.Add(new JObject { ["error"] = ex.Message });
            }

            scenes.Add(new JObject
            {
                ["name"] = scene.name,
                ["path"] = scene.path,
                ["roots"] = roots
            });
        }

        return new JObject
        {
            ["scenes"] = scenes,
            ["truncated"] = budget <= 0
        };
    }

    private static JObject Node(GameObject go, int depth, ref int budget, bool withComponents)
    {
        budget--;

        JObject node = new()
        {
            ["id"] = Ref(go),
            ["name"] = go.name,
            ["path"] = PathOf(go.transform),
            ["active"] = go.activeSelf
        };

        if (withComponents)
        {
            JArray components = new();

            foreach (Component component in go.GetComponents<Component>())
            {
                if (component != null)
                    components.Add(component.GetType().Name);
            }

            node["components"] = components;
        }

        if (depth > 0 && budget > 0 && go.transform.childCount > 0)
        {
            JArray children = new();

            for (int i = 0; i < go.transform.childCount; i++)
            {
                if (budget <= 0)
                    break;

                children.Add(Node(go.transform.GetChild(i).gameObject, depth - 1, ref budget, withComponents));
            }

            node["children"] = children;
        }

        return node;
    }

    private static JObject FindObjects(JObject args)
    {
        string nameFilter = McpJson.Str(args, "name");
        string tagFilter = McpJson.Str(args, "tag");
        string typeName = McpJson.Str(args, "type");
        int limit = Clamp(McpJson.Int(args, "limit", 50), 1, 500);
        bool includeExplorer = McpJson.Bool(args, "includeExplorer", false);

        Type searchType = null;

        if (!string.IsNullOrEmpty(typeName))
        {
            searchType = ResolveType(typeName);
            if (searchType == null)
                throw new Exception($"type not found: {typeName}");
        }

        UnityEngine.Object[] found = RuntimeHelper.FindObjectsOfTypeAll(searchType ?? typeof(GameObject));
        JArray results = new();
        int total = 0;

        foreach (UnityEngine.Object candidate in found)
        {
            GameObject go = candidate as GameObject;

            if (go == null)
            {
                Component component = candidate as Component;
                if (component != null)
                {
                    try
                    {
                        go = component.gameObject;
                    }
                    catch
                    {
                        continue;
                    }
                }
            }

            if (go == null)
                continue;

            bool inScene;

            try
            {
                inScene = go.scene.IsValid();
            }
            catch
            {
                inScene = false;
            }

            if (!inScene)
                continue;

            if (!includeExplorer && IsExplorerObject(go))
                continue;

            if (!string.IsNullOrEmpty(nameFilter) &&
                go.name.IndexOf(nameFilter, StringComparison.OrdinalIgnoreCase) < 0)
                continue;

            if (!string.IsNullOrEmpty(tagFilter))
            {
                string tag;

                try
                {
                    tag = go.tag;
                }
                catch
                {
                    tag = null;
                }

                if (!string.Equals(tag, tagFilter, StringComparison.Ordinal))
                    continue;
            }

            total++;

            if (results.Count >= limit)
                continue;

            results.Add(new JObject
            {
                ["id"] = Ref(go),
                ["name"] = go.name,
                ["path"] = PathOf(go.transform),
                ["active"] = go.activeSelf,
                ["type"] = candidate.GetType().Name
            });
        }

        return new JObject
        {
            ["found"] = total,
            ["returned"] = results.Count,
            ["objects"] = results
        };
    }

    private static JObject InspectObject(JObject args)
    {
        int id = McpJson.Int(args, "id", int.MinValue);

        if (id == int.MinValue)
            throw new Exception("'id' is required; get one from scene_hierarchy or find_objects");

        int maxMembers = Clamp(McpJson.Int(args, "maxMembers", 250), 10, 1000);
        UnityEngine.Object target = Resolve(id);

        if (target == null)
            throw new Exception($"object {id} not found (it may have been destroyed)");

        Type type = target.GetType();
        JArray members = new();
        int skipped = 0;

        AddMembers(target, type, BindingFlags.Instance, members, maxMembers, ref skipped);

        JObject result = new()
        {
            ["id"] = id,
            ["type"] = type.FullName,
            ["name"] = SafeName(target),
            ["members"] = members
        };

        if (skipped > 0)
            result["omittedMembers"] = skipped;

        if (target is GameObject gameObject)
        {
            JArray components = new();

            foreach (Component component in gameObject.GetComponents<Component>())
            {
                if (component == null)
                    continue;

                components.Add(new JObject
                {
                    ["id"] = Ref(component),
                    ["type"] = component.GetType().Name
                });
            }

            result["components"] = components;
        }

        return result;
    }

    private const BindingFlags MemberFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    private static void AddMembers(object target, Type type, BindingFlags scope, JArray members, int maxMembers, ref int skipped)
    {
        BindingFlags flags = scope | MemberFlags;
        bool isStatic = (scope & BindingFlags.Static) != 0;

        for (Type current = type; current != null && current != typeof(object); current = current.BaseType)
        {
            FieldInfo[] fields;

            try
            {
                fields = current.GetFields(flags);
            }
            catch
            {
                continue;
            }

            foreach (FieldInfo field in fields)
            {
                if (members.Count >= maxMembers)
                {
                    skipped++;
                    continue;
                }

                string value;

                try
                {
                    value = FormatValue(field.GetValue(target));
                }
                catch (Exception ex)
                {
                    value = "<error: " + ex.Message + ">";
                }

                members.Add(new JObject
                {
                    ["name"] = field.Name,
                    ["kind"] = "field",
                    ["type"] = field.FieldType.Name,
                    ["value"] = value,
                    ["readonly"] = field.IsInitOnly || field.IsLiteral,
                    ["static"] = isStatic
                });
            }

            PropertyInfo[] properties;

            try
            {
                properties = current.GetProperties(flags);
            }
            catch
            {
                continue;
            }

            foreach (PropertyInfo property in properties)
            {
                if (property.GetIndexParameters().Length > 0)
                    continue;

                if (property.GetGetMethod(true) == null)
                    continue;

                if (members.Count >= maxMembers)
                {
                    skipped++;
                    continue;
                }

                string value;

                try
                {
                    value = FormatValue(property.GetValue(target, null));
                }
                catch (Exception ex)
                {
                    value = "<error: " + ex.Message + ">";
                }

                members.Add(new JObject
                {
                    ["name"] = property.Name,
                    ["kind"] = "property",
                    ["type"] = property.PropertyType.Name,
                    ["value"] = value,
                    ["readonly"] = property.GetSetMethod(true) == null,
                    ["static"] = isStatic
                });
            }
        }
    }

    #endregion

    #region mutation + extras

    private static void RequireUnsafe(string tool)
    {
        if (!McpServer.UnsafeEnabled)
            throw new Exception($"{tool} is disabled; set \"unsafe\": true in mcp.json and restart the game");
    }

    private static int RequireId(JObject args)
    {
        int id = McpJson.Int(args, "id", int.MinValue);

        if (id == int.MinValue)
            throw new Exception("'id' is required; get one from scene_hierarchy or find_objects");

        return id;
    }

    private static UnityEngine.Object RequireObject(JObject args)
    {
        int id = RequireId(args);
        UnityEngine.Object target = Resolve(id);

        if (target == null)
            throw new Exception($"object {id} not found (it may have been destroyed)");

        return target;
    }

    private static JObject SetMember(JObject args)
    {
        RequireUnsafe("set_member");

        UnityEngine.Object target = RequireObject(args);
        string memberName = McpJson.Str(args, "member");

        if (string.IsNullOrEmpty(memberName))
            throw new Exception("'member' is required");

        JToken valueToken = McpJson.Get(args, "value");
        if (valueToken == null)
            throw new Exception("'value' is required");

        Type type = target.GetType();
        MemberInfo member = FindMember(type, memberName);

        if (member == null)
            throw new Exception($"member '{memberName}' not found on {type.Name}");

        if (member is FieldInfo field)
        {
            if (field.IsInitOnly || field.IsLiteral)
                throw new Exception($"field '{memberName}' is read-only");

            object previous = field.GetValue(target);
            field.SetValue(target, ConvertValue(valueToken, field.FieldType));

            return new JObject
            {
                ["id"] = target.GetInstanceID(),
                ["member"] = memberName,
                ["kind"] = "field",
                ["type"] = field.FieldType.Name,
                ["old"] = FormatValue(previous),
                ["new"] = FormatValue(field.GetValue(target))
            };
        }

        PropertyInfo property = (PropertyInfo)member;

        if (property.GetSetMethod(true) == null)
            throw new Exception($"property '{memberName}' has no setter");

        object oldValue = property.GetGetMethod(true) != null ? property.GetValue(target, null) : null;
        property.SetValue(target, ConvertValue(valueToken, property.PropertyType), null);

        return new JObject
        {
            ["id"] = target.GetInstanceID(),
            ["member"] = memberName,
            ["kind"] = "property",
            ["type"] = property.PropertyType.Name,
            ["old"] = FormatValue(oldValue),
            ["new"] = FormatValue(property.GetValue(target, null))
        };
    }

    private static JObject CallMethod(JObject args)
    {
        RequireUnsafe("call_method");

        UnityEngine.Object target = RequireObject(args);
        string methodName = McpJson.Str(args, "method");

        if (string.IsNullOrEmpty(methodName))
            throw new Exception("'method' is required");

        JArray provided = McpJson.Array(McpJson.Get(args, "args")) ?? new JArray();
        MethodInfo chosen = null;
        object[] chosenArgs = null;

        foreach (MethodInfo candidate in target.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            if (candidate.Name != methodName)
                continue;

            ParameterInfo[] parameters = candidate.GetParameters();

            if (parameters.Length != provided.Count)
                continue;

            object[] converted = new object[parameters.Length];
            bool ok = true;

            for (int i = 0; i < parameters.Length; i++)
            {
                try
                {
                    converted[i] = ConvertValue(provided[i], parameters[i].ParameterType);
                }
                catch
                {
                    ok = false;
                    break;
                }
            }

            if (!ok)
                continue;

            chosen = candidate;
            chosenArgs = converted;
            break;
        }

        if (chosen == null)
            throw new Exception($"no overload of '{methodName}' on {target.GetType().Name} accepts {provided.Count} argument(s)");

        object returned;

        try
        {
            returned = chosen.Invoke(target, chosenArgs);
        }
        catch (TargetInvocationException ex)
        {
            throw new Exception("method threw: " + (ex.InnerException != null ? ex.InnerException.Message : ex.Message));
        }

        JObject result = new()
        {
            ["id"] = target.GetInstanceID(),
            ["method"] = chosen.Name,
            ["declaringType"] = chosen.DeclaringType != null ? chosen.DeclaringType.Name : target.GetType().Name,
            ["returnsVoid"] = chosen.ReturnType == typeof(void)
        };

        if (chosen.ReturnType != typeof(void))
            result["result"] = returned == null ? McpJson.Null : new JValue(FormatValue(returned));

        return result;
    }

    private static JObject SetActive(JObject args)
    {
        RequireUnsafe("set_active");

        UnityEngine.Object target = RequireObject(args);
        JToken activeToken = McpJson.Get(args, "active");

        if (activeToken == null || activeToken.Type == JTokenType.Null)
            throw new Exception("'active' is required");

        GameObject gameObject = target as GameObject;

        if (gameObject == null)
        {
            Component component = target as Component;
            gameObject = component != null ? component.gameObject : null;
        }

        if (gameObject == null)
            throw new Exception($"{target.GetType().Name} has no GameObject");

        gameObject.SetActive(activeToken.Value<bool>());

        return new JObject
        {
            ["id"] = gameObject.GetInstanceID(),
            ["name"] = gameObject.name,
            ["activeSelf"] = gameObject.activeSelf,
            ["activeInHierarchy"] = gameObject.activeInHierarchy
        };
    }

    private static JObject TimeScale(JObject args)
    {
        double requested = McpJson.Num(args, "value", double.NaN);
        double previous = Time.timeScale;

        if (!double.IsNaN(requested))
            Time.timeScale = (float)Math.Max(0.0, Math.Min(100.0, requested));

        return new JObject
        {
            ["previous"] = previous,
            ["current"] = Time.timeScale,
            ["paused"] = Time.timeScale == 0.0
        };
    }

    private static JObject OpenInspector(JObject args)
    {
        UnityEngine.Object target = RequireObject(args);

        InspectorManager.Inspect(target);

        return new JObject
        {
            ["opened"] = true,
            ["id"] = target.GetInstanceID(),
            ["name"] = SafeName(target),
            ["type"] = target.GetType().Name
        };
    }

    private static JObject InspectType(JObject args)
    {
        string typeName = McpJson.Str(args, "type");

        if (string.IsNullOrEmpty(typeName))
            throw new Exception("'type' is required");

        Type type = ResolveType(typeName);

        if (type == null)
            throw new Exception($"type not found: {typeName}");

        int maxMembers = Clamp(McpJson.Int(args, "maxMembers", 250), 10, 1000);
        JArray members = new();
        int skipped = 0;

        AddMembers(null, type, BindingFlags.Static, members, maxMembers, ref skipped);

        JObject result = new()
        {
            ["type"] = type.FullName,
            ["members"] = members
        };

        if (skipped > 0)
            result["omittedMembers"] = skipped;

        return result;
    }

    private static JArray Screenshot(JObject args)
    {
        int maxWidth = Clamp(McpJson.Int(args, "maxWidth", 1280), 160, 3840);

        Texture2D captured = CaptureScreen();

        if (captured == null)
            throw new Exception("screen capture failed (no frame available)");

        int sourceWidth = captured.width;
        int sourceHeight = captured.height;
        int width = Math.Min(maxWidth, sourceWidth);
        int height = Math.Max(1, (int)Math.Round(width * (double)sourceHeight / Math.Max(1, sourceWidth)));

        Texture2D output = captured;
        RenderTexture scaled = null;

        try
        {
            if (width != sourceWidth || height != sourceHeight)
            {
                scaled = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32);
                Graphics.Blit(captured, scaled);

                RenderTexture previousActive = RenderTexture.active;
                RenderTexture.active = scaled;

                output = new Texture2D(width, height, TextureFormat.RGB24, false);
                output.ReadPixels(new Rect(0, 0, width, height), 0, 0);
                output.Apply();

                RenderTexture.active = previousActive;
            }

            byte[] png = EncodePng(output);

            if (png == null || png.Length == 0)
                throw new Exception("PNG encoding failed");

            JObject meta = new()
            {
                ["width"] = width,
                ["height"] = height,
                ["bytes"] = png.Length,
                ["source"] = $"{sourceWidth}x{sourceHeight}",
                ["scene"] = SceneManager.GetActiveScene().name
            };

            return new JArray
            {
                new JObject
                {
                    ["type"] = "image",
                    ["data"] = Convert.ToBase64String(png),
                    ["mimeType"] = "image/png"
                },
                new JObject
                {
                    ["type"] = "text",
                    ["text"] = McpJson.Compose(meta)
                }
            };
        }
        finally
        {
            if (output != null && output != captured)
                UnityEngine.Object.Destroy(output);

            if (captured != null)
                UnityEngine.Object.Destroy(captured);

            if (scaled != null)
                RenderTexture.ReleaseTemporary(scaled);
        }
    }

    /// <summary>
    /// Captures the current frame. The reference UnityEngine stub that UnityExplorer compiles
    /// against has no ScreenCapture type, so it is invoked reflectively and the backbuffer is
    /// used as a fallback.
    /// </summary>
    private static Texture2D CaptureScreen()
    {
        try
        {
            Type screenCapture = FindType("UnityEngine.ScreenCapture", "UnityEngine.ScreenCaptureModule");

            if (screenCapture != null)
            {
                MethodInfo method = screenCapture.GetMethod(
                    "CaptureScreenshotAsTexture",
                    BindingFlags.Public | BindingFlags.Static,
                    null,
                    Type.EmptyTypes,
                    null);

                if (method != null && method.Invoke(null, null) is Texture2D texture)
                    return texture;
            }
        }
        catch
        {
            // fall through to the backbuffer
        }

        int width = Screen.width;
        int height = Screen.height;
        RenderTexture previous = RenderTexture.active;
        RenderTexture.active = null;

        Texture2D captured = new(width, height, TextureFormat.RGB24, false);

        try
        {
            captured.ReadPixels(new Rect(0, 0, width, height), 0, 0);
            captured.Apply();
            return captured;
        }
        finally
        {
            RenderTexture.active = previous;
        }
    }

    /// <summary>
    /// Encodes a texture to PNG. The reference stub declares EncodeToPNG as a Texture2D instance
    /// method, while the real runtime exposes it as the ImageConversion extension, so both are
    /// tried through reflection.
    /// </summary>
    private static byte[] EncodePng(Texture2D texture)
    {
        Type imageConversion = FindType("UnityEngine.ImageConversion", "UnityEngine.ImageConversionModule");

        if (imageConversion != null)
        {
            try
            {
                MethodInfo method = imageConversion.GetMethod(
                    "EncodeToPNG",
                    BindingFlags.Public | BindingFlags.Static,
                    null,
                    new[] { typeof(Texture2D) },
                    null);

                if (method != null)
                    return (byte[])method.Invoke(null, new object[] { texture });
            }
            catch
            {
                // try the instance path below
            }
        }

        MethodInfo instance = typeof(Texture2D).GetMethod(
            "EncodeToPNG",
            BindingFlags.Public | BindingFlags.Instance,
            null,
            Type.EmptyTypes,
            null);

        if (instance != null)
        {
            try
            {
                return (byte[])instance.Invoke(texture, null);
            }
            catch
            {
                // fall through to the error
            }
        }

        throw new Exception("PNG encoding unavailable: neither ImageConversion.EncodeToPNG nor Texture2D.EncodeToPNG resolved");
    }

    private static Type FindType(string fullName, string moduleAssembly = null)
    {
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            string name = assembly.GetName().Name;

            if (string.IsNullOrEmpty(name) || !name.StartsWith("UnityEngine", StringComparison.Ordinal))
                continue;

            try
            {
                Type type = assembly.GetType(fullName, false);

                if (type != null)
                    return type;
            }
            catch
            {
                // ignore
            }
        }

        // Unity only loads a module assembly once something references it.
        if (!string.IsNullOrEmpty(moduleAssembly))
        {
            try
            {
                Type type = Assembly.Load(moduleAssembly).GetType(fullName, false);

                if (type != null)
                    return type;
            }
            catch
            {
                // module not present in this build
            }
        }

        return Type.GetType(fullName);
    }

    private static MemberInfo FindMember(Type type, string name)
    {
        for (Type current = type; current != null && current != typeof(object); current = current.BaseType)
        {
            FieldInfo field = current.GetField(name, BindingFlags.Instance | MemberFlags);

            if (field != null)
                return field;

            PropertyInfo property = current.GetProperty(name, BindingFlags.Instance | MemberFlags);

            if (property != null)
                return property;
        }

        return null;
    }

    private static object ConvertValue(JToken token, Type targetType)
    {
        Type nullable = Nullable.GetUnderlyingType(targetType);

        if (nullable != null)
            targetType = nullable;

        if (token == null || token.Type == JTokenType.Null)
        {
            if (targetType.IsValueType)
                throw new Exception($"cannot assign null to {targetType.Name}");

            return null;
        }

        if (targetType == typeof(string))
            return token.Type == JTokenType.String ? token.Value<string>() : token.ToString();

        if (targetType.IsEnum)
        {
            if (token.Type == JTokenType.Integer)
                return System.Enum.ToObject(targetType, token.Value<long>());

            return System.Enum.Parse(targetType, token.ToString(), true);
        }

        if (typeof(UnityEngine.Object).IsAssignableFrom(targetType))
        {
            if (token.Type != JTokenType.Integer)
                throw new Exception($"'{token}' is not an object id");

            int id = token.Value<int>();
            UnityEngine.Object referenced = Resolve(id);

            if (referenced == null)
                throw new Exception($"object {id} not found");

            if (!targetType.IsInstanceOfType(referenced))
                throw new Exception($"object {id} is {referenced.GetType().Name}, not {targetType.Name}");

            return referenced;
        }

        if (targetType == typeof(Vector2))
            return new Vector2(ArrayNumber(token, 0), ArrayNumber(token, 1));

        if (targetType == typeof(Vector3))
            return new Vector3(ArrayNumber(token, 0), ArrayNumber(token, 1), ArrayNumber(token, 2));

        if (targetType == typeof(Vector4))
            return new Vector4(ArrayNumber(token, 0), ArrayNumber(token, 1), ArrayNumber(token, 2), ArrayNumber(token, 3));

        if (targetType == typeof(Quaternion))
            return new Quaternion(ArrayNumber(token, 0), ArrayNumber(token, 1), ArrayNumber(token, 2), ArrayNumber(token, 3));

        if (targetType == typeof(Color))
            return new Color(ArrayNumber(token, 0), ArrayNumber(token, 1), ArrayNumber(token, 2), ArrayNumber(token, 3, 1f));

        if (targetType == typeof(Rect))
            return new Rect(ArrayNumber(token, 0), ArrayNumber(token, 1), ArrayNumber(token, 2), ArrayNumber(token, 3));

        try
        {
            return token.ToObject(targetType);
        }
        catch (Exception ex)
        {
            throw new Exception($"cannot convert '{token}' to {targetType.Name}: {ex.Message}");
        }
    }

    private static float ArrayNumber(JToken token, int index, float fallback = float.NaN)
    {
        JArray array = token as JArray;

        if (array == null)
            throw new Exception("expected an array of numbers, e.g. [x, y, z]");

        if (index >= array.Count)
        {
            if (!float.IsNaN(fallback))
                return fallback;

            throw new Exception($"expected at least {index + 1} numbers");
        }

        return array[index].Value<float>();
    }

    #endregion

    #region eval

    private static JObject EvalCSharp(JObject args)
    {
        if (!McpServer.UnsafeEnabled)
            throw new Exception("eval_csharp is disabled; set \"unsafe\": true in mcp.json and restart the game");

        string code = McpJson.Str(args, "code");

        if (string.IsNullOrEmpty(code))
            throw new Exception("'code' is required");

        if (evaluator == null || McpJson.Bool(args, "reset", false))
        {
            try
            {
                CreateEvaluator();
            }
            catch (Exception ex)
            {
                throw new Exception("evaluator initialization failed: " + Describe(ex));
            }
        }

        CompiledMethod repl;

        try
        {
            repl = evaluator.Compile(code);
        }
        catch (Exception ex)
        {
            evaluator.ClearOutput();
            throw new Exception("compile error: " + ex.Message);
        }

        string output = evaluator.ToString() ?? "";

        if (repl == null)
        {
            bool failed = ScriptEvaluator._reportPrinter != null && ScriptEvaluator._reportPrinter.ErrorsCount > 0;
            evaluator.ClearOutput();

            if (failed)
                throw new Exception("compile error:\n" + output);

            JObject compiled = new() { ["compiled"] = true };

            if (!string.IsNullOrEmpty(output.Trim()))
                compiled["output"] = output;

            return compiled;
        }

        object returned = null;

        try
        {
            repl.Invoke(ref returned);
        }
        catch (Exception ex)
        {
            evaluator.ClearOutput();
            throw new Exception("runtime error: " + ex.Message);
        }

        JObject result = new() { ["compiled"] = true };

        if (returned == null)
            result["result"] = McpJson.Null;
        else
            result["result"] = FormatValue(returned);

        if (!string.IsNullOrEmpty(output.Trim()))
            result["output"] = output;

        evaluator.ClearOutput();
        return result;
    }

    private static void CreateEvaluator()
    {
        evaluator = new ConsoleScriptEvaluator();
        evaluator.Initialize();

        foreach (string ns in DefaultUsings)
            evaluator.Compile("using " + ns + ";");

        evaluator.ClearOutput();
    }

    #endregion

    #region helpers

    private static int Ref(UnityEngine.Object obj)
    {
        int id = obj.GetInstanceID();
        objects[id] = new WeakReference(obj);
        return id;
    }

    private static UnityEngine.Object Resolve(int id)
    {
        if (objects.TryGetValue(id, out WeakReference reference))
        {
            UnityEngine.Object cached = reference.Target as UnityEngine.Object;

            if (cached != null)
                return cached;

            objects.Remove(id);
        }

        foreach (UnityEngine.Object candidate in RuntimeHelper.FindObjectsOfTypeAll(typeof(UnityEngine.Object)))
        {
            if (candidate != null && candidate.GetInstanceID() == id)
            {
                objects[id] = new WeakReference(candidate);
                return candidate;
            }
        }

        return null;
    }

    private static bool IsExplorerObject(GameObject go)
    {
        Transform transform = go.transform;

        while (transform != null)
        {
            string name = transform.name;

            if (name == "com.sinai.unityexplorer_Root" || name == "UniverseLibCanvas")
                return true;

            transform = transform.parent;
        }

        return false;
    }

    private static string PathOf(Transform transform)
    {
        StringBuilder sb = new();
        BuildPath(transform, sb);
        return sb.ToString();
    }

    private static void BuildPath(Transform transform, StringBuilder sb)
    {
        if (transform == null)
            return;

        if (transform.parent != null)
        {
            BuildPath(transform.parent, sb);
            sb.Append('/');
        }

        sb.Append(transform.name);
    }

    private static string FormatValue(object value)
    {
        if (value == null)
            return "null";

        if (value is string text)
            return Trim(text, 2000);

        if (value is UnityEngine.Object unityObject)
        {
            if (unityObject == null)
                return "null";

            string name;

            try
            {
                name = unityObject.name;
            }
            catch
            {
                name = "<destroyed>";
            }

            return $"{unityObject.GetType().Name}(\"{name}\") id={unityObject.GetInstanceID()}";
        }

        if (value is Vector2 v2)
            return $"({Number(v2.x)}, {Number(v2.y)})";

        if (value is Vector3 v3)
            return $"({Number(v3.x)}, {Number(v3.y)}, {Number(v3.z)})";

        if (value is Vector4 v4)
            return $"({Number(v4.x)}, {Number(v4.y)}, {Number(v4.z)}, {Number(v4.w)})";

        if (value is Quaternion q)
            return $"({Number(q.x)}, {Number(q.y)}, {Number(q.z)}, {Number(q.w)})";

        if (value is Color color)
            return $"RGBA({Number(color.r)}, {Number(color.g)}, {Number(color.b)}, {Number(color.a)})";

        if (value is Rect rect)
            return $"(x:{Number(rect.x)}, y:{Number(rect.y)}, w:{Number(rect.width)}, h:{Number(rect.height)})";

        if (value is Bounds bounds)
            return $"center {FormatValue(bounds.center)} size {FormatValue(bounds.size)}";

        if (value is float single)
            return Number(single);

        if (value is double number)
            return Number(number);

        if (value is decimal decimalValue)
            return decimalValue.ToString(CultureInfo.InvariantCulture);

        if (value is IEnumerable enumerable)
            return FormatEnumerable(enumerable);

        try
        {
            return Trim(value.ToString(), 2000);
        }
        catch
        {
            return "<unprintable " + value.GetType().Name + ">";
        }
    }

    private static string FormatEnumerable(IEnumerable enumerable)
    {
        StringBuilder sb = new();
        sb.Append('[');
        int count = 0;
        bool first = true;

        try
        {
            foreach (object item in enumerable)
            {
                if (!first)
                    sb.Append(", ");

                first = false;
                sb.Append(FormatValue(item));
                count++;

                if (count >= 6)
                {
                    sb.Append(", …");
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            sb.Append("<error: ").Append(ex.Message).Append('>');
        }

        sb.Append(']');
        return sb.ToString();
    }

    private static string SafeName(UnityEngine.Object obj)
    {
        try
        {
            return obj.name;
        }
        catch
        {
            return "<destroyed>";
        }
    }

    private static Type ResolveType(string name)
    {
        if (string.IsNullOrEmpty(name))
            return null;

        if (typeCache.TryGetValue(name, out Type cached))
            return cached;

        Type found = null;

        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            try
            {
                found = assembly.GetType(name, false);
            }
            catch
            {
                found = null;
            }

            if (found != null)
                break;
        }

        if (found == null)
        {
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;

                try
                {
                    types = assembly.GetTypes();
                }
                catch (ReflectionTypeLoadException ex)
                {
                    types = ex.Types;
                }
                catch
                {
                    continue;
                }

                if (types == null)
                    continue;

                foreach (Type type in types)
                {
                    if (type != null && string.Equals(type.Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        found = type;
                        break;
                    }
                }

                if (found != null)
                    break;
            }
        }

        if (found != null)
            typeCache[name] = found;

        return found;
    }

    private static int Clamp(int value, int min, int max)
        => value < min ? min : value > max ? max : value;

    /// <summary>
    /// Invariant number formatting: the game may run under any locale, and "0,025" /
    /// "(1,5, 2,5, 3,5)" would be ambiguous for a caller parsing the values.
    /// </summary>
    private static string Number(float value)
        => value.ToString("0.######", CultureInfo.InvariantCulture);

    private static string Number(double value)
        => value.ToString("0.######", CultureInfo.InvariantCulture);

    private static string Describe(Exception ex)
    {
        string text;

        try
        {
            text = ex.ToString();
        }
        catch
        {
            text = ex.Message;
        }

        return Trim(text, 4000);
    }

    private static string Trim(string value, int max)
    {
        if (string.IsNullOrEmpty(value))
            return value;

        return value.Length <= max ? value : value.Substring(0, max) + " …";
    }

    #endregion
}
