using System.Globalization;
using System.Text;

namespace Reprise;

internal static class DiagnosticText
{
    // ECMA-48 controls can operate a terminal. Unicode directional controls can
    // rearrange displayed fields, and line separators can start a new display row.
    public static bool IsUnsafe(char value) => char.IsControl(value) ||
        value is '\u061c' or '\u200e' or '\u200f' or >= '\u2028' and <= '\u202e' or >= '\u2066' and <= '\u2069';

    public static string Escape(string value, bool multiline = false)
    {
        StringBuilder? output = null;
        for (int i = 0; i < value.Length; i++)
        {
            char character = value[i];
            if (!IsUnsafe(character) || (multiline && character is '\n' or '\t'))
            {
                output?.Append(character);
                continue;
            }

            output ??= new StringBuilder(value.Length).Append(value.AsSpan(0, i));
            if (multiline && character == '\r' && i + 1 < value.Length && value[i + 1] == '\n')
            {
                continue;
            }
            _ = character switch
            {
                '\n' => output.Append("\\n"),
                '\r' => output.Append("\\r"),
                '\t' => output.Append("\\t"),
                _ => output.Append(CultureInfo.InvariantCulture, $"\\u{(int)character:X4}"),
            };
        }
        return output?.ToString() ?? value;
    }
}
