using System.Windows.Media;

namespace DroneFlasher.Models
{
    public enum LogLevel
    {
        Info,
        Success,
        Warning,
        Error,
        Gray,

        /// <summary>Technical detail for troubleshooting; hidden in the console unless "Детально" is on, always copied.</summary>
        Debug
    }

    public record LogEntry(string Text, Brush Color)
    {
        public LogLevel Level { get; init; } = LogLevel.Info;

        public LogEntry(string text, LogLevel level) : this(text, GetBrush(level)) => Level = level;

        private static Brush GetBrush(LogLevel level) => level switch
        {
            LogLevel.Success => Brushes.LimeGreen,
            LogLevel.Warning => Brushes.Orange,
            LogLevel.Error => Brushes.IndianRed,
            LogLevel.Gray => Brushes.Gray,
            LogLevel.Debug => Brushes.DimGray,
            _ => Brushes.DodgerBlue
        };
    }
}
