using System.Windows.Markup;

namespace ClipBar.App.Localization;

/// <summary>Resolves text once when XAML is loaded, using the startup UI language.</summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class TextExtension : MarkupExtension
{
    public string Key { get; set; } = string.Empty;

    public override object ProvideValue(IServiceProvider serviceProvider) => L.Get(Key);
}
