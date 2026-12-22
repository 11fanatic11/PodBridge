using System;
using System.Globalization;
using System.Windows.Data;

namespace PodBridge.App;

/// <summary>Binds a radio button to one value of an enum property.</summary>
public sealed class EnumMatch : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value?.ToString() == (string)parameter;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Enum.Parse(targetType, (string)parameter) : Binding.DoNothing;
}
