using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace SandSim.Core.Sim;

/// <summary>A field the deep copy leaves out: set to its default in the copy, or to an empty array for array fields
/// (per-step scratch that is re-allocated when its length does not match).</summary>
[AttributeUsage(AttributeTargets.Field)]
internal sealed class NoDeepCopyAttribute : Attribute { }

/// <summary>
/// Reflection deep copy of a simulation's object graph (used for replay snapshots). Arrays of plain values are copied
/// with Array.Clone; shared immutable data (materials, config, scene specs, strings) is shared; reference identity
/// inside the graph is kept (two fields pointing at one object still do in the copy).
/// </summary>
internal static class DeepCopier
{
    private static readonly HashSet<Type> Shared = new()
    {
        typeof(string), typeof(Type), typeof(Materials.MaterialTable), typeof(Materials.MaterialDef), typeof(SimData),
        typeof(SimConfig), typeof(HealthConfig), typeof(Harness.SceneSpec),
    };

    private static readonly Dictionary<Type, (FieldInfo F, bool Skip)[]> FieldCache = new();

    public static T Copy<T>(T source) where T : class
    {
        var map = new Dictionary<object, object>(ReferenceEqualityComparer.Instance);
        return (T)CopyObject(source, map)!;
    }

    private static readonly Dictionary<Type, bool> PlainStruct = new();
    private static bool IsPlainStruct(Type t)
    {
        lock (PlainStruct)
        {
            if (PlainStruct.TryGetValue(t, out bool v)) return v;
            bool plain = true;
            foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                if (!(f.FieldType.IsPrimitive || f.FieldType.IsEnum || f.FieldType.IsValueType && IsPlainStruct(f.FieldType))) { plain = false; break; }
            PlainStruct[t] = plain;
            return plain;
        }
    }

    /// <summary>The instance fields of t (base classes included), each with whether it is [NoDeepCopy] (looked up once
    /// per type, not per copied object).</summary>
    private static (FieldInfo F, bool Skip)[] Fields(Type t)
    {
        lock (FieldCache)
        {
            if (FieldCache.TryGetValue(t, out var fs)) return fs;
            var list = new List<(FieldInfo, bool)>();
            for (var c = t; c != null && c != typeof(object); c = c.BaseType)
                foreach (var f in c.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    list.Add((f, f.IsDefined(typeof(NoDeepCopyAttribute), false)));
            fs = list.ToArray();
            FieldCache[t] = fs;
            return fs;
        }
    }

    private static object? CopyObject(object? o, Dictionary<object, object> map)
    {
        if (o == null) return null;
        var t = o.GetType();
        if (t.IsPrimitive || t.IsEnum || Shared.Contains(t) || typeof(Delegate).IsAssignableFrom(t)) return o;
        if (t.IsValueType && IsPlainStruct(t)) return o;
        if (map.TryGetValue(o, out var done)) return done;
        if (t.IsArray)
        {
            var a = (Array)o;
            var et = t.GetElementType()!;
            if (et.IsPrimitive || et.IsEnum || (et.IsValueType && IsPlainStruct(et)) || Shared.Contains(et))
            {
                var c = (Array)a.Clone();
                map[o] = c;
                return c;
            }
            var copy = Array.CreateInstance(et, a.Length); // one-dimensional arrays only in this code base
            map[o] = copy;
            for (int i = 0; i < a.Length; i++) copy.SetValue(CopyObject(a.GetValue(i), map), i);
            return copy;
        }
        var n = RuntimeHelpers.GetUninitializedObject(t);
        if (!t.IsValueType) map[o] = n;
        foreach (var (f, skip) in Fields(t))
        {
            if (skip)
            {
                // Scratch arrays come back empty (code that uses them re-allocates on a length mismatch).
                if (f.FieldType.IsArray) f.SetValue(n, Array.CreateInstance(f.FieldType.GetElementType()!, 0));
                continue;
            }
            var v = f.GetValue(o);
            f.SetValue(n, CopyObject(v, map));
        }
        return n;
    }
}
