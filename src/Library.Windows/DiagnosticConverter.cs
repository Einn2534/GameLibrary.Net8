using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Library.Windows;

internal sealed class DiagnosticConverter:IValueConverter
{
 public object? Convert(object value,Type targetType,object parameter,CultureInfo culture)=>UiText.Diagnostic(value as string);
 public object ConvertBack(object value,Type targetType,object parameter,CultureInfo culture)=>DependencyProperty.UnsetValue;
}
