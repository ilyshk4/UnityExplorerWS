using System;
using System.Reflection;
using UnityEngine.SceneManagement;

#nullable enable

namespace UnityExplorer.ObjectExplorer;

/// <summary>
/// Compatibility layer for <see cref="Scene.handle"/>.
/// <para>
/// Unity 6.3 (6000.3) changed <c>Scene.handle</c> and the backing <c>Scene.m_Handle</c> field from
/// <c>int</c> to <c>SceneHandle</c>, a struct with implicit conversions. UnityExplorer is compiled
/// against much older UnityEngine assemblies, so a direct <c>scene.handle</c> access emits
/// <c>call int32 Scene::get_handle()</c>, which no longer resolves at runtime and throws
/// <c>MissingMethodException</c>. Routing every access through reflection keeps a single build
/// working on both old and new Unity versions.
/// </para>
/// <para>
/// Unity 6.7 (6000.7) made <c>SceneHandle</c> wrap an <c>EntityId</c> (index + version) and turned
/// its <c>SceneHandle -&gt; int</c> conversion into a <c>NotImplementedException</c>. The old code
/// invoked that conversion, so every scene lookup threw and the object explorer stopped updating.
/// The handle is therefore read as a <see cref="long"/>: the plain <c>int</c> on older versions,
/// and the <c>EntityId</c> raw value on 6.7+. Both keep the synthetic handles Unity uses for
/// "DontDestroyOnLoad" (-12) and "HideAndDontSave" (-1) as their negative values, so call sites can
/// keep comparing against those constants.
/// </para>
/// </summary>
internal static class SceneCompat
{
    private const BindingFlags InstanceFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    private static readonly PropertyInfo? HandleProperty = typeof(Scene).GetProperty("handle", InstanceFlags);

    private static readonly FieldInfo? HandleField = typeof(Scene).GetField("m_Handle", InstanceFlags);

    /// <summary>
    /// Reads <c>Scene.handle</c> and converts it to the stable <see cref="long"/> the rest of the
    /// explorer compares against. Null when this Unity version exposes no usable handle.
    /// </summary>
    private static readonly Func<object, long>? HandleConverter = CreateHandleConverter();

    /// <summary>Reads the handle of <paramref name="scene"/> as a <see cref="long"/> on any Unity version.</summary>
    internal static long GetHandle(Scene scene)
    {
        if (HandleProperty == null || HandleConverter == null)
        {
            return 0;
        }

        object? value = HandleProperty.GetValue(scene, null);
        return value == null ? 0 : HandleConverter(value);
    }

    /// <summary>Whether the handle identifies the synthetic "HideAndDontSave" asset scene.</summary>
    internal static bool IsAssetScene(Scene scene) => GetHandle(scene) == -1;

    /// <summary>Whether the handle identifies the synthetic "DontDestroyOnLoad" scene.</summary>
    internal static bool IsDontDestroyScene(Scene scene) => GetHandle(scene) == -12;

    /// <summary>
    /// Creates a <see cref="Scene"/> with the given handle, used for the synthetic
    /// "DontDestroyOnLoad" (-12) and "HideAndDontSave" (-1) entries.
    /// </summary>
    internal static Scene CreateScene(int handle)
    {
        object boxed = default(Scene);
        if (HandleField != null)
        {
            HandleField.SetValue(boxed, FromInt(HandleField.FieldType, handle));
        }
        return (Scene)boxed;
    }

    /// <summary>
    /// Converts an <see cref="int"/> to the type a reflected Unity method expects: <c>int</c> on
    /// older Unity versions, <c>SceneHandle</c> on 6.3+.
    /// </summary>
    internal static object FromInt(Type targetType, int value)
    {
        if (targetType == typeof(int))
        {
            return value;
        }
        if (targetType.IsEnum)
        {
            return Enum.ToObject(targetType, value);
        }

        ConstructorInfo? ctor = targetType.GetConstructor(InstanceFlags, null, new[] { typeof(int) }, null);
        if (ctor != null)
        {
            return ctor.Invoke(new object[] { value });
        }

        MethodInfo? op = FindImplicit(targetType, typeof(int), targetType);
        if (op != null)
        {
            return op.Invoke(null, new object[] { value });
        }

        FieldInfo? inner = targetType.GetField("m_Handle", InstanceFlags);
        if (inner != null)
        {
            object boxed = Activator.CreateInstance(targetType)!;
            inner.SetValue(boxed, Convert.ChangeType(value, inner.FieldType));
            return boxed;
        }

        throw new NotSupportedException($"Cannot convert int to {targetType.FullName} for a Unity Scene handle.");
    }

    /// <summary>
    /// Builds the handle reader once, because the probe costs a thrown exception on Unity 6.7 and
    /// <see cref="GetHandle"/> runs every frame.
    /// </summary>
    private static Func<object, long>? CreateHandleConverter()
    {
        if (HandleProperty == null)
        {
            return null;
        }

        Type handleType = HandleProperty.PropertyType;

        if (handleType == typeof(int))
        {
            return value => (int)value;
        }
        if (handleType == typeof(uint))
        {
            return value => (uint)value;
        }
        if (handleType == typeof(long))
        {
            return value => (long)value;
        }
        if (handleType == typeof(ulong))
        {
            return value => unchecked((long)(ulong)value);
        }

        // Unity 6.3/6.4: SceneHandle still converts to int, which is the handle the rest of the
        // explorer was written against (and keeps the -1 / -12 synthetic values).
        MethodInfo? toInt = FindImplicit(handleType, handleType, typeof(int));
        if (toInt != null && CanInvokeHandleConversion(toInt, handleType))
        {
            return value => (int)toInt.Invoke(null, new[] { value })!;
        }

        // Unity 6.7+: that conversion throws, and SceneHandle wraps an EntityId instead. Its raw
        // 64-bit value carries index and version, and the synthetic handles still land on -1 and
        // -12 because their entity ids are all-ones / all-ones-minus-eleven.
        if (TryGetEntityIdReader(handleType, out Func<object, long>? entityReader))
        {
            return entityReader;
        }

        return null;
    }

    /// <summary>
    /// True when the reflected <c>SceneHandle -&gt; int</c> operator is actually implemented.
    /// Unity 6.7 ships the operator but throws <see cref="NotImplementedException"/> from it.
    /// </summary>
    private static bool CanInvokeHandleConversion(MethodInfo op, Type handleType)
    {
        try
        {
            op.Invoke(null, new[] { Activator.CreateInstance(handleType) });
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Builds a reader for the <c>EntityId</c> a Unity 6.7+ <c>SceneHandle</c> wraps, either
    /// directly (<c>SceneHandle.m_Value</c>) or through <c>SceneHandle.ToEntityId()</c>.
    /// </summary>
    private static bool TryGetEntityIdReader(Type handleType, out Func<object, long>? reader)
    {
        reader = null;

        FieldInfo? entityField = handleType.GetField("m_Value", InstanceFlags)
                                 ?? handleType.GetField("m_EntityId", InstanceFlags)
                                 ?? handleType.GetField("m_Handle", InstanceFlags);

        MethodInfo? toEntityId = handleType.GetMethod("ToEntityId", InstanceFlags);

        if (entityField == null && toEntityId == null)
        {
            return false;
        }

        Func<object, object?>? getEntityId = entityField != null
            ? value => entityField.GetValue(value)
            : value => toEntityId!.Invoke(value, null);

        reader = handle =>
        {
            object? entityId = getEntityId(handle);
            return entityId == null ? 0 : EntityIdToLong(entityId);
        };

        // Probe once so a wrong assumption falls through to the next strategy instead of throwing
        // on every frame.
        try
        {
            reader(Activator.CreateInstance(handleType)!);
            return true;
        }
        catch
        {
            reader = null;
            return false;
        }
    }

    /// <summary>Packs an <c>EntityId</c> into the same <see cref="long"/> space as the old int handle.</summary>
    private static long EntityIdToLong(object entityId)
    {
        Type type = entityId.GetType();

        FieldInfo? raw = type.GetField("m_rawData", InstanceFlags)
                         ?? type.GetField("m_RawData", InstanceFlags);
        if (raw != null)
        {
            object? value = raw.GetValue(entityId);
            return value switch
            {
                ulong u => unchecked((long)u),
                long l => l,
                uint ui => ui,
                int i => i,
                _ => Convert.ToInt64(value),
            };
        }

        PropertyInfo? index = type.GetProperty("Index", InstanceFlags);
        PropertyInfo? version = type.GetProperty("Version", InstanceFlags);
        if (index != null && version != null)
        {
            ulong idx = Convert.ToUInt32(index.GetValue(entityId, null));
            ulong ver = Convert.ToUInt32(version.GetValue(entityId, null));
            return unchecked((long)(idx | (ver << 32)));
        }

        return Convert.ToInt64(entityId);
    }

    /// <summary>Finds <c>op_Implicit</c> declared on <paramref name="declaredOn"/> with the given signature.</summary>
    private static MethodInfo? FindImplicit(Type declaredOn, Type parameterType, Type returnType)
    {
        foreach (MethodInfo method in declaredOn.GetMethods(BindingFlags.Public | BindingFlags.Static))
        {
            if (method.Name != "op_Implicit" || method.ReturnType != returnType)
            {
                continue;
            }

            ParameterInfo[] parameters = method.GetParameters();
            if (parameters.Length == 1 && parameters[0].ParameterType == parameterType)
            {
                return method;
            }
        }

        return null;
    }
}
