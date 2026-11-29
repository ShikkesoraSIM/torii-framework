// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Components;
using IComponent = Microsoft.AspNetCore.Components.IComponent;

namespace osu.Framework.Graphics.Declarative.Skins
{
    /// <summary>
    /// A component whose parameters a skin can change with <c>&lt;skin-set selector="..." Param="value" /&gt;</c>.
    /// </summary>
    /// <remarks>
    /// Implementations must re-apply the skin's values every time the parent sets parameters, otherwise the parent's next render
    /// puts the original values back. The usual implementation:
    /// <code>
    /// public override Task SetParametersAsync(ParameterView parameters)
    /// {
    ///     parameters.SetParameterProperties(this);
    ///     SkinParameters.ApplyTo(this);
    ///     return base.SetParametersAsync(ParameterView.Empty);
    /// }
    /// </code>
    /// </remarks>
    public interface ISkinConfigurable : IComponent
    {
    }

    /// <summary>
    /// Parameter values set by <c>&lt;skin-set&gt;</c> patches, per component instance, and the string → parameter type conversion.
    /// </summary>
    public static class SkinParameters
    {
        private static readonly ConditionalWeakTable<IComponent, Dictionary<string, (PropertyInfo Property, object? Value)>> overrides = new();
        private static readonly ConcurrentDictionary<string, Type?> typeLookup = new();

        /// <summary>Applies the skin's values for <paramref name="component"/> (if any) to its parameter properties.</summary>
        public static void ApplyTo(IComponent component)
        {
            if (!overrides.TryGetValue(component, out var values))
                return;

            foreach (var (property, value) in values.Values)
                property.SetValue(component, value);
        }

        /// <summary>Whether the component's current parameter values already equal the skin's values.</summary>
        internal static bool IsApplied(IComponent component)
        {
            if (!overrides.TryGetValue(component, out var values))
                return true;

            return values.Values.All(v => EqualityComparer<object?>.Default.Equals(v.Property.GetValue(component), v.Value));
        }

        internal static void Set(IComponent component, PropertyInfo property, object? value)
        {
            var values = overrides.GetValue(component, _ => new Dictionary<string, (PropertyInfo, object?)>(StringComparer.Ordinal));
            values[property.Name] = (property, value);
        }

        internal static void Clear(IComponent component) => overrides.Remove(component);

        /// <summary>
        /// Finds the <c>[Parameter]</c> property <paramref name="name"/> (case-insensitive) on <paramref name="componentType"/>
        /// and converts <paramref name="raw"/> to its type.
        /// </summary>
        /// <remarks>
        /// Supported: strings, booleans (an empty value means <c>true</c>, as in HTML), numbers, enums (<c>Play</c> or <c>ButtonSystemState.Play</c>),
        /// types with a string <see cref="TypeConverter"/>, and static members written as <c>Type.Member</c> (e.g. <c>FontAwesome.Solid.Lock</c>).
        /// Delegates, event callbacks and render fragments can't be set from a skin.
        /// </remarks>
        public static bool TryBind(Type componentType, string name, string raw, out PropertyInfo? property, out object? value, out string? error)
        {
            value = null;
            error = null;

            property = componentType.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                                    .FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)
                                                         && p.GetCustomAttribute<ParameterAttribute>() != null
                                                         && p.CanWrite);

            if (property == null)
            {
                error = $"{componentType.Name} has no parameter '{name}'";
                return false;
            }

            var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;

            if (typeof(Delegate).IsAssignableFrom(type) || type.Name.StartsWith("EventCallback", StringComparison.Ordinal) || type == typeof(RenderFragment)
                || (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(RenderFragment<>)))
            {
                error = $"{componentType.Name}.{property.Name} ({type.Name}) can't be set from a skin";
                return false;
            }

            string s = raw.Trim();

            try
            {
                if (type == typeof(string))
                    value = raw;
                else if (type == typeof(bool))
                    value = s.Length == 0 || bool.Parse(s);
                else if (type.IsEnum)
                    value = Enum.Parse(type, s.Contains('.') ? s[(s.LastIndexOf('.') + 1)..] : s, ignoreCase: true);
                else if (typeof(IConvertible).IsAssignableFrom(type) && type.IsPrimitive || type == typeof(decimal))
                    value = Convert.ChangeType(s, type, CultureInfo.InvariantCulture);
                else if (tryResolveStaticMember(s, type, out object? member))
                    value = member;
                else
                {
                    var converter = TypeDescriptor.GetConverter(type);
                    if (!converter.CanConvertFrom(typeof(string)))
                    {
                        error = $"can't convert '{raw}' to {type.Name} for {componentType.Name}.{property.Name} (use a static member such as Type.Member)";
                        return false;
                    }

                    value = converter.ConvertFromInvariantString(s);
                }
            }
            catch (Exception e) when (e is FormatException or ArgumentException or InvalidCastException or OverflowException or NotSupportedException)
            {
                error = $"invalid value '{raw}' for {componentType.Name}.{property.Name} ({type.Name}): {e.Message}";
                return false;
            }

            return true;
        }

        /// <summary>Resolves <c>Some.Type.Member</c> to a static field / property of <paramref name="expected"/> type.</summary>
        private static bool tryResolveStaticMember(string path, Type expected, out object? value)
        {
            value = null;

            int dot = path.LastIndexOf('.');
            if (dot <= 0 || dot == path.Length - 1)
                return false;

            string typePath = path[..dot];
            string memberName = path[(dot + 1)..];

            var owner = typeLookup.GetOrAdd(typePath, findType);
            if (owner == null)
                return false;

            const BindingFlags flags = BindingFlags.Public | BindingFlags.Static | BindingFlags.IgnoreCase;

            if (owner.GetProperty(memberName, flags) is { } prop && expected.IsAssignableFrom(prop.PropertyType))
            {
                value = prop.GetValue(null);
                return true;
            }

            if (owner.GetField(memberName, flags) is { } field && expected.IsAssignableFrom(field.FieldType))
            {
                value = field.GetValue(null);
                return true;
            }

            return false;
        }

        private static Type? findType(string typePath)
        {
            string suffix = "." + typePath;

            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;

                try
                {
                    types = assembly.GetTypes();
                }
                catch (ReflectionTypeLoadException e)
                {
                    types = e.Types.Where(t => t != null).ToArray()!;
                }

                foreach (var t in types)
                {
                    string? full = t.FullName?.Replace('+', '.');
                    if (full != null && (full == typePath || full.EndsWith(suffix, StringComparison.Ordinal)))
                        return t;
                }
            }

            return null;
        }
    }
}
