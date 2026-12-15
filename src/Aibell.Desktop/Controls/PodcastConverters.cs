using Avalonia.Data.Converters;
using Avalonia.Media;

namespace Aibell.Desktop.Controls;

public static class PodcastConverters
{
    private static readonly Geometry All = Geometry.Parse("M12,3 A9,9 0 1 1 11.99,3 Z M3,12 L21,12 M12,3 C8,7 8,17 12,21 C16,17 16,7 12,3");
    private static readonly Dictionary<string, Geometry> Icons = new(StringComparer.Ordinal)
    {
        ["Technology"] = Geometry.Parse("M5,5 L19,5 L19,19 L5,19 Z M9,9 L15,9 L15,15 L9,15 Z M9,2 L9,5 M15,2 L15,5 M9,19 L9,22 M15,19 L15,22 M2,9 L5,9 M2,15 L5,15 M19,9 L22,9 M19,15 L22,15"),
        ["Games"] = Geometry.Parse("M7,7 L17,7 C21,7 23,19 19,19 L15,15 L9,15 L5,19 C1,19 3,7 7,7 Z M6,11 L10,11 M8,9 L8,13 M16,10 L16,11 M19,12 L19,13"),
        ["History"] = Geometry.Parse("M3,8 L12,3 L21,8 Z M5,10 L5,18 M10,10 L10,18 M14,10 L14,18 M19,10 L19,18 M3,21 L21,21"),
        ["Science"] = Geometry.Parse("M9,3 L15,3 M10,3 L10,10 L4,20 L20,20 L14,10 L14,3 M7,15 L17,15"),
        ["Investments"] = Geometry.Parse("M4,21 L4,14 L8,14 L8,21 M10,21 L10,10 L14,10 L14,21 M16,21 L16,5 L20,5 L20,21 M3,10 L10,5 L14,7 L21,2"),
        ["News"] = Geometry.Parse("M4,4 L20,4 L20,20 L4,20 Z M7,7 L12,7 L12,12 L7,12 Z M15,7 L18,7 M15,10 L18,10 M7,15 L18,15 M7,18 L18,18"),
        ["Interviews"] = Geometry.Parse("M9,3 L15,3 L15,13 L9,13 Z M6,10 L6,13 C6,20 18,20 18,13 L18,10 M12,18 L12,22 M8,22 L16,22"),
        ["Other"] = Geometry.Parse("M4,4 L10,4 L10,10 L4,10 Z M14,4 L20,4 L20,10 L14,10 Z M4,14 L10,14 L10,20 L4,20 Z M14,14 L20,14 L20,20 L14,20 Z")
    };

    public static readonly FuncValueConverter<string?, Geometry> CategoryIcon = new(category =>
        category is not null && Icons.TryGetValue(category, out Geometry? icon) ? icon : All);
}
