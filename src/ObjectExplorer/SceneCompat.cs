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
/// </summary>
internal static class SceneCompat
{
    private const BindingFlags InstanceFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    private static readonly PropertyInfo? HandleProperty = typeof(Scene).GetProperty("handle", InstanceFlags);

    private static readonly FieldInfo? HandleField = typeof(Scene).GetField("m_Handle", InstanceFlags);

    /// <summary>Reads <see cref="Scene.handle"/> as an <see cref="int"/> on any Unity version.</summary>
    internal static int GetHandle(Scene scene)
    {
        object? value = HandleProperty?.GetValue(scene, null);
        return ToInt(value);
    }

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
        MethodInfo? op = targetType.GetMethod("op_Implicit", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(int) }, null);
        if (op != null && op.ReturnType == targetType)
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

    private static int ToInt(object? value)
    {
        if (value == null)
        {
            return 0;
        }
        if (value is int intValue)
        {
            return intValue;
        }
        Type type = value.GetType();
        MethodInfo? op = type.GetMethod("op_Implicit", BindingFlags.Public | BindingFlags.Static, null, new[] { type }, null);
        if (op != null && op.ReturnType == typeof(int))
        {
            return (int)op.Invoke(null, new[] { value });
        }
        FieldInfo? inner = type.GetField("m_Handle", InstanceFlags);
        if (inner != null)
        {
            return Convert.ToInt32(inner.GetValue(value));
        }
        return Convert.ToInt32(value);
    }
}