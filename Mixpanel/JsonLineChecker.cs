using System.Collections.Generic;

namespace mixpanel
{
    /// <summary>
    /// Checks that a line read from a queue file is one complete JSON object.
    /// Value.Deserialize can't be used for this: it accepts some damaged input and can loop
    /// forever on others. This check doesn't recurse, so deep nesting can't overflow the stack.
    /// </summary>
    internal static class JsonLineChecker
    {
        internal static bool IsValid(string line)
        {
            int i = 0;
            SkipWhitespace(line, ref i);
            if (i == line.Length || line[i] != '{') return false;

            // The closing brackets still expected, innermost on top.
            Stack<char> closers = new Stack<char>();
            bool needValue = true;
            do
            {
                SkipWhitespace(line, ref i);
                if (i == line.Length) return false;
                char c = line[i];

                if (!needValue)
                {
                    i++;
                    if (c == closers.Peek())
                    {
                        closers.Pop();
                    }
                    else if (c == ',')
                    {
                        if (closers.Peek() == '}' && !ReadKey(line, ref i)) return false;
                        needValue = true;
                    }
                    else
                    {
                        return false;
                    }
                }
                else if (c == '{' || c == '[')
                {
                    i++;
                    char closer = c == '{' ? '}' : ']';
                    closers.Push(closer);
                    SkipWhitespace(line, ref i);
                    if (i < line.Length && line[i] == closer) needValue = false; // empty
                    else if (c == '{' && !ReadKey(line, ref i)) return false;
                }
                else
                {
                    if (!ReadSimpleValue(line, ref i)) return false;
                    needValue = false;
                }
            } while (closers.Count > 0);

            SkipWhitespace(line, ref i);
            return i == line.Length;
        }

        private static void SkipWhitespace(string line, ref int i)
        {
            while (i < line.Length && (line[i] == ' ' || line[i] == '\t' || line[i] == '\r' || line[i] == '\n')) i++;
        }

        private static bool ReadKey(string line, ref int i)
        {
            SkipWhitespace(line, ref i);
            if (!ReadString(line, ref i)) return false;
            SkipWhitespace(line, ref i);
            return ReadChar(line, ref i, ':');
        }

        private static bool ReadSimpleValue(string line, ref int i)
        {
            if (line[i] == '"') return ReadString(line, ref i);
            // NaN and Infinity aren't valid JSON, but Value writes them, and the PlayerPrefs queue
            // sends them too. The server decides what to do with them.
            return ReadWord(line, ref i, "true") || ReadWord(line, ref i, "false") || ReadWord(line, ref i, "null")
                || ReadWord(line, ref i, "NaN") || ReadWord(line, ref i, "Infinity") || ReadWord(line, ref i, "-Infinity")
                || ReadNumber(line, ref i);
        }

        private static bool ReadString(string line, ref int i)
        {
            if (!ReadChar(line, ref i, '"')) return false;
            while (i < line.Length)
            {
                char c = line[i++];
                if (c == '"') return true;
                if (c < ' ') return false;
                if (c != '\\') continue;

                if (i == line.Length) return false;
                char escaped = line[i++];
                if (escaped == 'u')
                {
                    for (int end = i + 4; i < end; i++)
                    {
                        if (i == line.Length || !IsHexDigit(line[i])) return false;
                    }
                }
                else if ("\"\\/bfnrt".IndexOf(escaped) < 0)
                {
                    return false;
                }
            }
            return false; // no closing quote
        }

        private static bool ReadNumber(string line, ref int i)
        {
            ReadChar(line, ref i, '-');
            if (!ReadChar(line, ref i, '0') && !ReadDigits(line, ref i)) return false;
            if (ReadChar(line, ref i, '.') && !ReadDigits(line, ref i)) return false;
            if (ReadChar(line, ref i, 'e') || ReadChar(line, ref i, 'E'))
            {
                if (!ReadChar(line, ref i, '+')) ReadChar(line, ref i, '-');
                return ReadDigits(line, ref i);
            }
            return true;
        }

        private static bool ReadDigits(string line, ref int i)
        {
            int start = i;
            while (i < line.Length && line[i] >= '0' && line[i] <= '9') i++;
            return i > start;
        }

        private static bool ReadChar(string line, ref int i, char expected)
        {
            if (i == line.Length || line[i] != expected) return false;
            i++;
            return true;
        }

        private static bool ReadWord(string line, ref int i, string word)
        {
            if (string.CompareOrdinal(line, i, word, 0, word.Length) != 0) return false;
            i += word.Length;
            return true;
        }

        private static bool IsHexDigit(char c)
        {
            return (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
        }
    }
}
