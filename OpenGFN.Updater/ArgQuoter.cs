using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace OpenGFN.Updater
{
    internal static class ArgQuoter
    {
        public static string JoinArguments(IEnumerable<string> args)
        {
            if (args == null)
                return string.Empty;

            return string.Join(" ", args.Select(QuoteSingle));
        }

        public static string QuoteSingle(string arg)
        {
            if (arg == null)
                return "\"\"";

            if (arg.Length > 0 && !arg.Any(c => char.IsWhiteSpace(c) || c == '"'))
                return arg;

            var sb = new StringBuilder();
            sb.Append('"');

            int backslashes = 0;
            foreach (char c in arg)
            {
                if (c == '\\')
                {
                    backslashes++;
                }
                else if (c == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                    backslashes = 0;
                }
                else
                {
                    if (backslashes > 0)
                    {
                        sb.Append('\\', backslashes);
                        backslashes = 0;
                    }
                    sb.Append(c);
                }
            }

            if (backslashes > 0)
                sb.Append('\\', backslashes * 2);

            sb.Append('"');
            return sb.ToString();
        }
    }
}
