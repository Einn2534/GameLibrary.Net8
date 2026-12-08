using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Library.Windows;

internal sealed class MediaSummaryConverter:IValueConverter
{
 public object Convert(object value,Type targetType,object parameter,CultureInfo culture)=>UiText.MediaSummary(value as string??"");
 public object ConvertBack(object value,Type targetType,object parameter,CultureInfo culture)=>DependencyProperty.UnsetValue;
}
