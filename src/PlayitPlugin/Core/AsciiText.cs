using System.Text;

namespace PlayitPlugin.Core
{
    /// <summary>
    /// playit only accepts printable ASCII in tunnel names and descriptions. AMP names are free text.
    /// </summary>
    public static class AsciiText
    {
        public static string Clean(string? text, int maxLength)
        {
            if (string.IsNullOrEmpty(text))
            {
                return "";
            }

            var builder = new StringBuilder(text.Length);
            var pendingSpace = false;
            foreach (var c in text)
            {
                if (c is >= '!' and <= '~')
                {
                    if (pendingSpace && builder.Length > 0)
                    {
                        builder.Append(' ');
                    }

                    pendingSpace = false;
                    builder.Append(c);
                }
                else
                {
                    pendingSpace = true;
                }

                if (builder.Length >= maxLength)
                {
                    break;
                }
            }

            return builder.ToString(0, System.Math.Min(builder.Length, maxLength)).TrimEnd();
        }
    }
}
