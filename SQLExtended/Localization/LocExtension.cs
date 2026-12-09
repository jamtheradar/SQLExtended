using System;
using System.Windows.Markup;

namespace SQLExtended.Localization;

/// <summary>
/// XAML helper: <c>Text="{loc:Loc History_Refresh}"</c> resolves the key through <see cref="Loc"/> at load
/// time and hands the property the translated string.
/// </summary>
/// <remarks>
/// <para>
/// It deliberately returns a <see cref="string"/> and not a <see cref="System.Windows.Data.Binding"/>.
/// WPF cannot turn a custom markup extension into a binding: only the built-in <c>{Binding}</c> has its own
/// BAML record, and an extension that hands back a <c>Binding</c> object has the object itself assigned to
/// the property. The result was <c>XamlParseException: Set property 'System.Windows.Window.Title' threw an
/// exception. &lt;&lt; ArgumentException: "System.Windows.Data.Binding" is not a valid value for property
/// "Title"</c> — every window that used this extension failed to construct.
/// </para>
/// <para>
/// Applying the binding yourself (<c>BindingOperations.SetBinding</c> plus returning
/// <see cref="System.Windows.DependencyProperty.UnsetValue"/>, the shape <c>{Binding}</c> uses internally)
/// does not work either: BAML has already emitted a property assignment for the attribute, and the reader
/// applies it, so <c>UnsetValue</c> clears the binding that was just installed.
/// </para>
/// <para>
/// Consequence: text is fixed when the window is loaded. The language comes from the shell's UI culture and
/// there is no switch in the product, so nothing changes under a loaded window; this note exists so nobody
/// re-introduces the Binding and takes the shell down with it.
/// </para>
/// </remarks>
[MarkupExtensionReturnType(typeof(string))]
public sealed class LocExtension : MarkupExtension
{
    public LocExtension()
    {
    }

    public LocExtension(string key)
    {
        Key = key;
    }

    [ConstructorArgument("key")]
    public string Key { get; set; }

    public override object ProvideValue(IServiceProvider serviceProvider) =>
        string.IsNullOrEmpty(Key) ? string.Empty : Loc.Instance[Key];
}