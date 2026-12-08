using System.Globalization;
using System.Windows;
using System.Windows.Data;
using Library.Core;

namespace Library.Windows;

internal sealed class PreferredReleaseConverter:IValueConverter
{
 public object? Convert(object value,Type targetType,object parameter,CultureInfo culture)=>value is WorkRow row?row.PreferredReleaseNeedsReview?UiText.Diagnostic("複数の選択：要確認"):row.PreferredReleaseLabel:null;
 public object ConvertBack(object value,Type targetType,object parameter,CultureInfo culture)=>DependencyProperty.UnsetValue;
}
