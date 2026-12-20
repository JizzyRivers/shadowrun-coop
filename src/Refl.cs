using System;
using System.Collections;
using System.Reflection;

namespace ShadowrunCoop
{
    /// <summary>Tolerant reflection helpers (field or property, any visibility) so one DLL fits every game build.</summary>
    public static class Refl
    {
        const BindingFlags I = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        const BindingFlags S = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

        public static object Get(object o, string name)
        {
            if (o == null) return null;
            for (Type t = o.GetType(); t != null; t = t.BaseType)
            {
                PropertyInfo p = t.GetProperty(name, I | BindingFlags.DeclaredOnly);
                if (p != null && p.GetIndexParameters().Length == 0) return p.GetValue(o, null);
                FieldInfo f = t.GetField(name, I | BindingFlags.DeclaredOnly);
                if (f != null) return f.GetValue(o);
            }
            return null;
        }

        public static bool Set(object o, string name, object v)
        {
            if (o == null) return false;
            for (Type t = o.GetType(); t != null; t = t.BaseType)
            {
                PropertyInfo p = t.GetProperty(name, I | BindingFlags.DeclaredOnly);
                if (p != null && p.CanWrite) { p.SetValue(o, v, null); return true; }
                FieldInfo f = t.GetField(name, I | BindingFlags.DeclaredOnly);
                if (f != null) { f.SetValue(o, v); return true; }
            }
            return false;
        }

        public static object GetStatic(Type t, string name)
        {
            if (t == null) return null;
            for (Type c = t; c != null; c = c.BaseType)
            {
                PropertyInfo p = c.GetProperty(name, S | BindingFlags.DeclaredOnly);
                if (p != null) return p.GetValue(null, null);
                FieldInfo f = c.GetField(name, S | BindingFlags.DeclaredOnly);
                if (f != null) return f.GetValue(null);
            }
            return null;
        }

        public static int Int(object o, string name, int dflt) { object v = Get(o, name); return v is int ? (int)v : dflt; }
        public static bool Bool(object o, string name, bool dflt) { object v = Get(o, name); return v is bool ? (bool)v : dflt; }

        public static object Call(object o, string method, params object[] args)
        {
            for (Type t = o.GetType(); t != null; t = t.BaseType)
            {
                foreach (MethodInfo m in t.GetMethods(I | BindingFlags.DeclaredOnly))
                {
                    if (m.Name != method) continue;
                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length < args.Length) continue;
                    object[] full = new object[ps.Length];
                    bool ok = true;
                    for (int i = 0; i < ps.Length; i++)
                    {
                        if (i < args.Length) { full[i] = args[i]; if (args[i] != null && !ps[i].ParameterType.IsInstanceOfType(args[i]) && Nullable.GetUnderlyingType(ps[i].ParameterType) == null) { ok = false; break; } }
                        else if (ps[i].IsOptional) full[i] = ps[i].DefaultValue is DBNull || ps[i].DefaultValue == null ? (ps[i].ParameterType.IsValueType ? Activator.CreateInstance(ps[i].ParameterType) : null) : ps[i].DefaultValue;
                        else { ok = false; break; }
                    }
                    if (!ok) continue;
                    return m.Invoke(o, full);
                }
            }
            throw new MissingMethodException(o.GetType().Name + "." + method);
        }
    }
}
