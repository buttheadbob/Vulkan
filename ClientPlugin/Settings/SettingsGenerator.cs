using ClientPlugin.Settings.Elements;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;


namespace ClientPlugin.Settings;

internal class AttributeInfo
{
    public IElement ElementType;
    public string Name;
    public string Tab;
    public string Label;
    public string Description;
    public bool IsSeparator;
    public Func<object> Getter;
    public Action<object> Setter;
}

// One option row of the settings screen: its controls plus what the details panel shows on hover.
internal class SettingsRow
{
    public AttributeInfo Info;
    public List<Control> Controls;
}

// Builds the settings screen rows from the [Separator]/[Checkbox]/[Slider]/... attributes on Config, grouped into
// tabs by the separators' `tab` argument, and snapshots/restores the values for the screen's Cancel button.
internal class SettingsGenerator
{
    public readonly string Name;

    private readonly List<AttributeInfo> attributes;
    private readonly List<PropertyInfo> editableProperties;

    public SettingsGenerator()
    {
        attributes = ExtractAttributes();
        editableProperties = typeof(Config).GetProperties()
            .Where(p => p.CanRead && p.CanWrite && p.GetCustomAttributes().Any(a => a is IElement))
            .ToList();
        Name = Config.Current.Title;
    }

    // Tabs in declaration order.
    public List<string> Tabs => attributes.Select(a => a.Tab).Distinct().ToList();

    // Fresh controls for every row (the screen is recreated on every open).
    public List<SettingsRow> CreateRows()
    {
        return attributes.Select(info => new SettingsRow
        {
            Info = info,
            Controls = info.ElementType.GetControls(info.Name, info.Getter, info.Setter),
        }).ToList();
    }

    public Dictionary<PropertyInfo, object> Snapshot() =>
        editableProperties.ToDictionary(p => p, p => p.GetValue(Config.Current));

    public static void Restore(Dictionary<PropertyInfo, object> snapshot)
    {
        foreach (var entry in snapshot)
        {
            if (!Equals(entry.Key.GetValue(Config.Current), entry.Value))
                entry.Key.SetValue(Config.Current, entry.Value);
        }
    }

    private static bool ValidateType(Type type, List<Type> typesList)
    {
        return typesList.Any(t => t.IsAssignableFrom(type));
    }

    private static Delegate GetDelegate(MethodInfo methodInfo)
    {
        // Reconstruct the type
        Type[] methodArgs = methodInfo.GetParameters().Select(p => p.ParameterType).ToArray();
        Type type = Expression.GetDelegateType(methodArgs.Concat(new[] { methodInfo.ReturnType }).ToArray());

        // Create a delegate
        return Delegate.CreateDelegate(type, null, methodInfo);
    }

    // Label/Description are public fields on the element attributes (Checkbox, Slider, Dropdown, ...).
    private static string FieldText(object element, string field) =>
        element.GetType().GetField(field)?.GetValue(element) as string;

    private static List<AttributeInfo> ExtractAttributes()
    {
        var config = new List<AttributeInfo>();
        var tab = "General";

        AttributeInfo Describe(IElement element, string name, Func<object> getter, Action<object> setter)
        {
            if (element is SeparatorAttribute separator && separator.Tab != null)
                tab = separator.Tab;
            return new AttributeInfo
            {
                ElementType = element,
                Name = name,
                Tab = tab,
                IsSeparator = element is SeparatorAttribute,
                Label = element is SeparatorAttribute s ? s.Caption : Tools.Tools.GetLabelOrDefault(name, FieldText(element, "Label")),
                Description = FieldText(element, "Description"),
                Getter = getter,
                Setter = setter,
            };
        }

        foreach (var propertyInfo in typeof(Config).GetProperties())
        {
            var name = propertyInfo.Name;
            foreach (var attribute in propertyInfo.GetCustomAttributes())
            {
                if (attribute is IElement element)
                {
                    if (!ValidateType(propertyInfo.PropertyType, element.SupportedTypes))
                    {
                        throw new Exception(
                            $"Element {element.GetType().Name} for {name} expects "
                            + $"{string.Join("/", element.SupportedTypes)} but "
                            + $"recieved {propertyInfo.PropertyType.FullName}");
                    }
                    config.Add(Describe(element, name, Getter, Setter));
                }
            }

            continue;

            object Getter() => propertyInfo.GetValue(Config.Current);
            void Setter(object value) => propertyInfo.SetValue(Config.Current, value);
        }

        foreach (var methodInfo in typeof(Config).GetMethods())
        {
            string name = methodInfo.Name;
            foreach (var attribute in methodInfo.GetCustomAttributes())
            {
                if (attribute is IElement element)
                {
                    if (!ValidateType(typeof(Delegate), element.SupportedTypes))
                    {
                        throw new Exception(
                            $"Element {element.GetType().Name} for {name} expects "
                            + $"{string.Join("/", element.SupportedTypes)} but "
                            + $"recieved {typeof(Delegate).FullName}");
                    }
                    var method = GetDelegate(methodInfo);
                    config.Add(Describe(element, name, () => method, null));
                }
            }
        }

        return config;
    }
}
