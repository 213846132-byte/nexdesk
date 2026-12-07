using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using NexDesk.Mesh.Core;
using NexDesk.Mesh.ViewModels;

namespace NexDesk.Mesh
{
    public sealed class BoolToVisibilityConverter : IValueConverter
    {
        public bool Invert { get; set; }

        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            bool flag = value is bool b && b;
            if (Invert) flag = !flag;
            return flag ? Visibility.Visible : Visibility.Collapsed;
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => Binding.DoNothing;
    }

    public sealed class StringNotEmptyToVisibilityConverter : IValueConverter
    {
        public bool Invert { get; set; }

        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            bool hasText = value is string s && !string.IsNullOrWhiteSpace(s);
            if (Invert) hasText = !hasText;
            return hasText ? Visibility.Visible : Visibility.Collapsed;
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => Binding.DoNothing;
    }

    public sealed class IntZeroToVisibilityConverter : IValueConverter
    {
        public bool ShowWhenZero { get; set; } = true;

        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            int count = value is int n ? n : 0;
            bool visible = ShowWhenZero ? count == 0 : count > 0;
            return visible ? Visibility.Visible : Visibility.Collapsed;
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => Binding.DoNothing;
    }

    public sealed class LatencyToBrushConverter : IValueConverter
    {
        private static readonly Brush Good = Freeze(0x34, 0xE8, 0xC6);
        private static readonly Brush Fair = Freeze(0xF5, 0xB9, 0x47);
        private static readonly Brush Poor = Freeze(0xF2, 0x5C, 0x69);
        private static readonly Brush None = Freeze(0x8A, 0x9F, 0xBA);

        private static Brush Freeze(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            return value is LatencyLevel level ? level switch
            {
                LatencyLevel.Good => Good,
                LatencyLevel.Fair => Fair,
                LatencyLevel.Poor => Poor,
                _ => None,
            } : None;
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => Binding.DoNothing;
    }

    public sealed class CheckLevelToBrushConverter : IValueConverter
    {
        private static readonly Brush Ok = Freeze(0x34, 0xE8, 0xC6);
        private static readonly Brush Info = Freeze(0x4E, 0xA1, 0xFF);
        private static readonly Brush Warn = Freeze(0xF5, 0xB9, 0x47);
        private static readonly Brush Fail = Freeze(0xF2, 0x5C, 0x69);

        private static Brush Freeze(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            return value is CheckLevel level ? level switch
            {
                CheckLevel.Ok => Ok,
                CheckLevel.Info => Info,
                CheckLevel.Warn => Warn,
                _ => Fail,
            } : Info;
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => Binding.DoNothing;
    }

    public sealed class RouteBadgeBgConverter : IValueConverter
    {
        private static readonly Brush SelfBg = Freeze(0x28, 0x4E, 0xA1, 0xFF);
        private static readonly Brush P2PBg = Freeze(0x24, 0x34, 0xE8, 0xC6);
        private static readonly Brush RelayBg = Freeze(0x28, 0xF5, 0xB9, 0x47);

        private static Brush Freeze(byte a, byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
            brush.Freeze();
            return brush;
        }

        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            if (value is PeerItem peer)
            {
                if (peer.IsSelf) return SelfBg;
                return peer.IsP2P ? P2PBg : RelayBg;
            }
            return RelayBg;
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => Binding.DoNothing;
    }

    public sealed class RouteBadgeFgConverter : IValueConverter
    {
        private static readonly Brush SelfFg = Freeze(0x74, 0xB9, 0xFF);
        private static readonly Brush P2PFg = Freeze(0x34, 0xE8, 0xC6);
        private static readonly Brush RelayFg = Freeze(0xF5, 0xB9, 0x47);

        private static Brush Freeze(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            if (value is PeerItem peer)
            {
                if (peer.IsSelf) return SelfFg;
                return peer.IsP2P ? P2PFg : RelayFg;
            }
            return RelayFg;
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => Binding.DoNothing;
    }
}
