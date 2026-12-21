using System;
using System.Collections.Generic;
using System.Diagnostics.SymbolStore;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using static SignalDescriptionLanguage.SDLParser;

namespace SignalDescriptionLanguage
{
    public static class SDLParser
    {
        const string numExpr = "(0x)?[0-9a-fA-F]+";
        const string valExpr = $"([hlHL!=]{numExpr})";
        const string byteExpr = $"([bB]{numExpr})";
        const string strExpr = "([sS]\"([^\"\\\\]|\\\\.)+\")";
        const string nameExpr = "(\\[[0-9a-zA-Z]+\\])";

        static Regex initialReg = new Regex("^\\$[01]$");
        static Regex valueReg = new Regex($"^{valExpr}$");
        static Regex byteReg = new Regex($"^{byteExpr}$");
        static Regex strReg = new Regex($"^{strExpr}$");
        static Regex nameReg = new Regex($"^{nameExpr}$");

        static Regex groupReg = new($"^{{((<[0-9a-zA-Z]+>,)?((\\s*({nameExpr}|{valExpr}|{byteExpr}|{strExpr})\\s*[,}}])+))(?<=}})({numExpr})$");
        
        static Regex commentReg = new Regex("//.*$", RegexOptions.Multiline);
        static Regex commentBlockReg = new Regex("/\\*.*?\\*/");

        /// <summary>
        /// Removes // and /* */ comments in a single pass that knows about strings, so a comment
        /// marker inside a string is kept, "//" inside a block comment does not hide its "*/", and
        /// a block comment cannot start inside one string and end inside another (F186).
        /// An unterminated block comment is left in place so that it is reported as an invalid token.
        /// </summary>
        private static string StripComments(string Input)
        {
            StringBuilder result = new StringBuilder(Input.Length);
            bool inString = false;
            int pos = 0;

            while (pos < Input.Length)
            {
                char c = Input[pos];

                if (inString)
                {
                    result.Append(c);

                    if (c == '\\' && pos + 1 < Input.Length)
                    {
                        result.Append(Input[pos + 1]);
                        pos += 2;
                        continue;
                    }

                    if (c == '"')
                        inString = false;

                    pos++;
                    continue;
                }

                if (c == '/' && pos + 1 < Input.Length && Input[pos + 1] == '/')
                {
                    int end = Input.IndexOf('\n', pos);
                    pos = end < 0 ? Input.Length : end;
                    continue;
                }

                if (c == '/' && pos + 1 < Input.Length && Input[pos + 1] == '*')
                {
                    int end = Input.IndexOf("*/", pos + 2, StringComparison.Ordinal);

                    if (end < 0)
                    {
                        result.Append(Input, pos, Input.Length - pos);
                        break;
                    }

                    pos = end + 2;
                    continue;
                }

                if (c == '"')
                    inString = true;

                result.Append(c);
                pos++;
            }

            return result.ToString();
        }

        public static IToken[] GetTokens(string Input)
        {

            // Comments are stripped in one string-aware pass (F186); commentReg and commentBlockReg are no longer used here.
            string clean = StripComments(Input);
            clean = clean.Replace("\r", "").Replace("\n", "");

            string semicolonScape = Guid.NewGuid().ToString();

            var escaped = clean.Replace("\\;", semicolonScape);

            // Trim before discarding empties, so a whitespace-only segment (e.g. after the last ';') is skipped (F187).
            string[] sTokens = escaped.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            for (int buc = 0; buc < sTokens.Length; buc++)
                sTokens[buc] = sTokens[buc].Trim().Replace(semicolonScape, "\\;");

            List<IToken> tokens = new List<IToken>();

            foreach(var token in sTokens) 
            {
                var type = GetTokenType(token);

                switch(type) 
                {
                    case TokenType.InitialValue:
                        tokens.Add(new InitialToken(token));
                        break;
                    case TokenType.Value:
                        tokens.Add(new ValueToken(token));
                        break;
                    case TokenType.Byte:
                        tokens.Add(new ByteToken(token));
                        break;
                    case TokenType.String:
                        tokens.Add(new StringToken(token));
                        break;
                    case TokenType.Group:
                        tokens.Add(new GroupToken(token));
                        break;
                    case TokenType.GroupName: 
                        tokens.Add(new GroupNameToken(token));
                        break;
                    default:
                        throw new InvalidTokenException($"Invalid token found (\"{token}\").");
                }
            }

            return tokens.ToArray();

        }

        public static TokenType GetTokenType(string Token)
        {
            if(initialReg.IsMatch(Token))
                return TokenType.InitialValue;

            if (valueReg.IsMatch(Token))
                return TokenType.Value;

            if (byteReg.IsMatch(Token))
                return TokenType.Byte;

            if (strReg.IsMatch(Token))
                return TokenType.String;

            if (nameReg.IsMatch(Token))
                return TokenType.GroupName;

            if(groupReg.IsMatch(Token))
                return TokenType.Group;

            return TokenType.None;
        }

        public static bool[] GetSamples(ValueToken Token, ref bool SignalState)
        {
            bool[] samples = new bool[Token.Value];
            switch (Token.ValueType)
            {
                case ValueTokenType.High:
                    SignalState = true;
                    break;
                case ValueTokenType.Low:
                    SignalState = false;
                    break;
                case ValueTokenType.Equal:
                    break;
                case ValueTokenType.Invert:
                    SignalState = !SignalState;
                    break;
                default:

                    throw new InvalidTokenException($"Invalid value token type: {Token.ValueType}");
            }

            Array.Fill(samples, SignalState);
            return samples;
        }

        public static bool[] GetSamples(ByteToken Token, IEnumerable<GroupToken> NamedGroups, ref bool SignalState)
        {
            return GetByteSamples(Token.Value, Token.ByteType == ByteTokenType.ByteLM, NamedGroups, ref SignalState);
        }

        public static bool[] GetSamples(StringToken Token, IEnumerable<GroupToken> NamedGroups, ref bool SignalState)
        {
            string unEscaped = UnescapeString(Token.Value);

            byte[] bytes = Encoding.ASCII.GetBytes(unEscaped);

            List<bool> samples = new List<bool>();

            foreach (byte b in bytes)
                samples.AddRange(GetByteSamples(b, Token.StringType == StringTokenType.StringLM, NamedGroups, ref SignalState));

            return samples.ToArray();
        }

        private static string UnescapeString(string Value)
        {
            // One pass, so an escaped backslash followed by 'n' stays a backslash and an 'n' (F189).
            // Unknown escapes are kept as they are, as the chained Replace calls did.
            StringBuilder result = new StringBuilder(Value.Length);

            for (int buc = 0; buc < Value.Length; buc++)
            {
                char c = Value[buc];

                if (c != '\\' || buc + 1 >= Value.Length)
                {
                    result.Append(c);
                    continue;
                }

                char next = Value[buc + 1];

                switch (next)
                {
                    case 'a': result.Append('\a'); break;
                    case 'b': result.Append('\b'); break;
                    case 'f': result.Append('\f'); break;
                    case 'n': result.Append('\n'); break;
                    case 'r': result.Append('\r'); break;
                    case 't': result.Append('\t'); break;
                    case 'v': result.Append('\v'); break;
                    case '\\': result.Append('\\'); break;
                    case '"': result.Append('"'); break;
                    case ';': result.Append(';'); break;
                    case ',': result.Append(','); break;
                    default: result.Append(c).Append(next); break;
                }

                buc++;
            }

            return result.ToString();
        }

        private static bool[] GetByteSamples(byte Value, bool LSBtoMSB, IEnumerable<GroupToken> NamedGroups, ref bool SignalState)
        {
            List<bool> byteSamples = new List<bool>();

            var zeroGroup = NamedGroups.FirstOrDefault(g => g.GroupName == "0");
            var oneGroup = NamedGroups.FirstOrDefault(g => g.GroupName == "1");

            if (zeroGroup == null || oneGroup == null)
                throw new MissingGroupException("Found byte/string value but groups \"0\"/\"1\" are missing.");

            for (int buc = 0; buc < 8; buc++)
            {
                if ((Value & (LSBtoMSB ? (1 << buc) : (128 >> buc))) == 0)
                    byteSamples.AddRange(GetSamples(zeroGroup, NamedGroups, ref SignalState));
                else
                    byteSamples.AddRange(GetSamples(oneGroup, NamedGroups, ref SignalState));
            }

            return byteSamples.ToArray();
        }

        public static bool[] GetSamples(GroupNameToken Token, IEnumerable<GroupToken> NamedGroups, ref bool SignalState)
        {
            var group = NamedGroups.FirstOrDefault(g => g.GroupName == Token.Name);

            if (group == null)
                throw new MissingGroupException($"Cannot find a group named \"{Token.Name}\".");

            return GetSamples(group, NamedGroups, ref SignalState);
        }

        public static bool[] GetSamples(GroupToken Group, IEnumerable<GroupToken> NamedGroups, ref bool SignalState)
        {
            List<bool> samples = new List<bool>();

            for (int buc = 0; buc < Group.Repeats; buc++)
            {
                foreach (var token in Group.Tokens)
                {
                    switch (token.TokenType)
                    {
                        case TokenType.Value:
                            samples.AddRange(GetSamples((ValueToken)token, ref SignalState));
                            break;
                        case TokenType.Byte:
                            samples.AddRange(GetSamples((ByteToken)token, NamedGroups, ref SignalState));
                            break;
                        case TokenType.String:
                            samples.AddRange(GetSamples((StringToken)token, NamedGroups, ref SignalState));
                            break;
                        case TokenType.GroupName:
                            samples.AddRange(GetSamples((GroupNameToken)token, NamedGroups, ref SignalState));
                            break;
                        default:
                            throw new InvalidTokenException($"Found invalid token in group: \"{token.Source}\"");
                    }
                }

                // A body that generates no samples only changes the signal state, and any change of a two-valued state
                // (keep, set, clear or invert) done an odd number of times equals doing it once, and an even number twice.
                // So the body runs at most twice: a huge repeat count such as {h0}2147483647 spun for billions of passes
                // (F185). A body's length does not depend on the state, so one empty pass means every pass is empty
                if (samples.Count == 0 && (Group.Repeats % 2 == 1 || buc == 1))
                    break;
            }

            return samples.ToArray();
        }

        private static int NumberParse(string Input)
        {
            if (string.IsNullOrWhiteSpace(Input))
                throw new InvalidNumberException($"Number has an incorrect value: {Input}");

            if (Input.Length > 2 && Input.Substring(0, 2).ToLower() == "0x")
            {
                if (Input.Length < 3)
                    throw new InvalidNumberException($"Number has an incorrect value: {Input}");

                string hexNum = Input.Substring(2, Input.Length - 2);
                int res;

                if (!int.TryParse(hexNum, System.Globalization.NumberStyles.HexNumber, CultureInfo.InvariantCulture, out res))
                    throw new InvalidNumberException($"Cannot parse hex number: {Input}");

                return res;
            }
            else
            {
                int res;

                if (!int.TryParse(Input, out res))
                    throw new InvalidNumberException($"Cannot parse decimal number: {Input}");

                return res;
            }
        }

        #region Enumerations
        public enum TokenType
        {
            None,
            InitialValue,
            Group,
            GroupName,
            Value,
            Byte,
            String
        }
        public enum ValueTokenType
        { 
            None,
            High,
            Low,
            Invert,
            Equal
        }
        public enum ByteTokenType
        {
            ByteLM,
            ByteML
        }
        public enum StringTokenType
        {
            StringLM,
            StringML
        }
        #endregion

        #region Token definitions
        public interface IToken
        {
            public string Source { get; }
            public TokenType TokenType { get; }
        }
        public class InitialToken : IToken
        {
            public string Source { get; private set; }
            public InitialToken(string Input)
            {
                if (string.IsNullOrWhiteSpace(Input) || Input.Length < 2 || GetTokenType(Input) != TokenType.InitialValue)
                    throw new InvalidTokenException($"Token is not an initial token (\"{Input}\").");

                int val = NumberParse(Input.Substring(1));

                if (val < 0 || val > 1)
                    throw new InvalidTokenException("Start condition must be \"0\" or \"1\".");

                Value = val == 0 ? false : true;
                Source = Input;
            }
            public TokenType TokenType { get { return TokenType.InitialValue; } }
            public bool Value { get; set; }
        }
        public class ValueToken : IToken
        {
            public string Source { get; private set; }
            public ValueToken(string Input) 
            {
                if (string.IsNullOrWhiteSpace(Input) || Input.Length < 2 || GetTokenType(Input) != TokenType.Value)
                    throw new InvalidTokenException($"Token is not a value (\"{Input}\").");

                string valType = Input.Substring(0, 1);
                int val = NumberParse(Input.Substring(1));

                if (val < 0)
                    throw new InvalidTokenException($"Value out of range (\"{Input}\")");

                switch (valType)
                {
                    case "h":
                    case "H":
                        ValueType = ValueTokenType.High;
                        break;
                    case "l":
                    case "L":
                        ValueType = ValueTokenType.Low;
                        break;
                    case "!":
                        ValueType = ValueTokenType.Invert;
                        break;
                    case "=":
                        ValueType = ValueTokenType.Equal;
                        break;

                    default:
                        throw new InvalidTokenException("Token is not a value.");

                }

                Value = val;
                Source = Input;
                
            }
            public TokenType TokenType { get { return TokenType.Value; } }
            public ValueTokenType ValueType { get; set; }
            public int Value { get; set; }
        }
        public class ByteToken : IToken
        {
            public string Source { get; private set; }
            public ByteToken(string Input)
            {
                if (string.IsNullOrWhiteSpace(Input) || Input.Length < 2 || GetTokenType(Input) != TokenType.Byte)
                    throw new InvalidTokenException($"Token is not a byte (\"{Input}\").");

                string valType = Input.Substring(0, 1);
                int val = NumberParse(Input.Substring(1));
                if (val < 0 || val > 255)
                    throw new InvalidTokenException($"Byte value out of range (\"{Input}\")");

                if (valType == "b")
                    ByteType = ByteTokenType.ByteLM;
                else
                    ByteType = ByteTokenType.ByteML;

                Value = (byte)val;
                Source = Input;

            }
            public TokenType TokenType { get { return TokenType.Byte; } }
            public ByteTokenType ByteType { get; set; }
            public byte Value { get; set; }
        }
        public class StringToken : IToken
        {
            public string Source { get; private set; }
            public StringToken(string Input)
            {
                if (string.IsNullOrWhiteSpace(Input) || Input.Length < 4 || GetTokenType(Input) != TokenType.String)
                    throw new InvalidTokenException($"Token is not a string (\"{Input}\").");

                string valType = Input.Substring(0, 1);
                string val = Input.Substring(2,Input.Length - 3);

                // Strings are sent as ASCII bytes; reject other characters rather than silently sending '?' (F189).
                if (UnescapeString(val).Any(ch => ch > 127))
                    throw new InvalidTokenException($"String contains non-ASCII characters (\"{Input}\").");

                if (valType == "s")
                    StringType = StringTokenType.StringLM;
                else
                    StringType = StringTokenType.StringML;

                Value = val;
                Source = Input;

            }
            public TokenType TokenType { get { return TokenType.String; } }
            public StringTokenType StringType { get; set; }
            public string Value { get; set; }
        }
        public class GroupNameToken : IToken
        {
            public string Source { get; private set; }
            public GroupNameToken(string Input)
            {
                if (string.IsNullOrWhiteSpace(Input) || Input.Length < 3 || GetTokenType(Input) != TokenType.GroupName)
                    throw new InvalidTokenException($"Token is not a group name (\"{Input}\").");

                Name = Input.Substring(1, Input.Length - 2);
                Source = Input;
            }
            public TokenType TokenType { get { return TokenType.GroupName; } }
            public string Name { get; set; }
        }
        public class GroupToken : IToken
        {
            public string Source { get; private set; }
            public GroupToken(string Input)
            {
                if (string.IsNullOrWhiteSpace(Input) || Input.Length < 3 || GetTokenType(Input) != TokenType.Group)
                    throw new InvalidTokenException($"Token is not a group (\"{Input}\").");

                var match = groupReg.Match(Input);

                // Take the items from the regex's own captures instead of deleting every '}' and splitting
                // on ',', so a '}' or ',' inside a string stays in the string (F188). Group 4 is one
                // item with its separator, group 5 the item alone. Only the last separator may be '}'.
                var itemSeparators = match.Groups[4].Captures;

                for (int buc = 0; buc < itemSeparators.Count - 1; buc++)
                {
                    if (itemSeparators[buc].Value.EndsWith("}"))
                        throw new InvalidGroupException($"Unexpected \"}}\" inside group (\"{Input}\").");
                }

                string[] internalTokens = match.Groups[5].Captures.Select(c => c.Value.Trim()).ToArray();

                if (!string.IsNullOrWhiteSpace(match.Groups[2].Value))
                    GroupName = match.Groups[2].Value.Replace("<", "").Replace(">", "").Replace(",", "");

                List<IToken> tokens = new List<IToken>();

                foreach (var token in internalTokens)
                {
                    switch (GetTokenType(token))
                    {
                        case TokenType.Value:
                            tokens.Add(new ValueToken(token));
                            break;
                        case TokenType.Byte:
                            tokens.Add(new ByteToken(token));
                            break;
                        case TokenType.String:
                            tokens.Add(new StringToken(token));
                            break;
                        case TokenType.GroupName:
                            tokens.Add(new GroupNameToken(token));
                            break;

                        default:
                            throw new InvalidTokenException($"Invalid token in group (\"{token}\").");
                    }
                }

                if(tokens.Count == 0)
                    throw new InvalidGroupException($"Group contains no tokens (\"{Input}\").");

                // NumberParse, so a hex repeat count (accepted by the regex) works as it does elsewhere (F189).
                Repeats = NumberParse(match.Groups[13].Value);
                Tokens = tokens.ToArray();
                Source = Input;
            }
            public TokenType TokenType { get { return TokenType.Group; } }
            public string? GroupName { get; set; }
            public IToken[] Tokens { get; set; }
            public int Repeats { get; set; }
        }
        #endregion
        /// <summary>
        /// Tokenized SDL class, used to parse and convert a text source to tokens and samples
        /// </summary>
        public class TokenizedSDL
        {
            string source;
            IToken[] tokens;
            public string Source { get { return source; } }
            public IToken[] Tokens
            {
                get
                {
                    return tokens;
                }
            }
            public bool? InitialValue
            {
                get
                {
                    return (tokens.FirstOrDefault(t => t.TokenType == TokenType.InitialValue)
                        as InitialToken)?.Value;
                }
            }
            public ValueToken[] Values
            {
                get
                {
                    return tokens.Where(t => t.TokenType == TokenType.Value)
                        .Cast<ValueToken>().ToArray();
                }
            }
            public ByteToken[] Bytes
            {
                get
                {
                    return tokens.Where(t => t.TokenType == TokenType.Byte)
                        .Cast<ByteToken>().ToArray();
                }
            }
            public StringToken[] Strings
            {
                get
                {
                    return tokens.Where(t => t.TokenType == TokenType.String)
                        .Cast<StringToken>().ToArray();
                }
            }
            public GroupNameToken[] GroupNames
            {
                get
                {
                    return tokens.Where(t => t.TokenType == TokenType.GroupName)
                        .Cast<GroupNameToken>().ToArray();
                }
            }
            public GroupToken[] Groups
            {
                get
                {
                    return tokens.Where(t => t.TokenType == TokenType.Group)
                        .Cast<GroupToken>().ToArray();
                }
            }
            public GroupToken[] NamedGroups
            {
                get
                {
                    return tokens.Where(t => t.TokenType == TokenType.Group &&
                    (!string.IsNullOrWhiteSpace((t as GroupToken).GroupName)))
                        .Cast<GroupToken>().ToArray();
                }
            }
            public TokenizedSDL(string Input)
            {
                source = Input;
                tokens = GetTokens(Input);

                var values = Values;
                var names = GroupNames;
                var groups = Groups;
                var namedGroups = NamedGroups;

                var missingNames = names.Where(n => !namedGroups.Any(ng => ng.GroupName == n.Name)).Select(n => n.Name).ToArray();
                var missingNamesInGroups = groups.SelectMany(g => g.Tokens
                    .Where(t => t.TokenType == TokenType.GroupName)
                    .Cast<GroupNameToken>()
                    .Where(n => !namedGroups.Any(ng => ng.GroupName == n.Name))
                    .Select(n => n.Name))
                    .ToArray();

                List<string> missing = new List<string>();
                if (missingNames != null)
                    missing.AddRange(missingNames);
                if (missingNamesInGroups != null)
                    missing.AddRange(missingNamesInGroups);

                if (missing.Count > 0)
                {
                    string missingString = string.Join(", ", missing.Distinct());
                    throw new MissingGroupException($"Missing named groups: {missingString}");
                }

                // Bytes and strings inside groups need the bit groups too, not only top-level ones (F184).
                var needsBitGroups = (Bytes != null && Bytes.Length > 0) || (Strings != null && Strings.Length > 0) ||
                    groups.Any(g => g.Tokens.Any(t => t.TokenType == TokenType.Byte || t.TokenType == TokenType.String));

                if (needsBitGroups)
                {
                    if (!NamedGroups.Any(g => g.GroupName == "0") || !NamedGroups.Any(g => g.GroupName == "1"))
                        throw new MissingGroupException($"Definition contains bytes/strings but groups \"0\"/\"1\" are not defined.");
                }

                var duplicatedNames = namedGroups.GroupBy(g => g.GroupName)
                    .Where(gg => gg.Count() > 1)
                    .Select(gg => gg.Key)
                    .ToArray();

                if (duplicatedNames != null && duplicatedNames.Length > 0)
                    throw new DuplicatedGroupException($"Found duplicated named groups: {string.Join(", ", duplicatedNames)}");

                // A group that references itself, directly or through others, would recurse forever in ToSamples (F183).
                CheckGroupCycles(namedGroups);
            }

            /// <summary>
            /// Rejects named groups that reference themselves, directly or through other groups (F183).
            /// A byte or string token references groups "0" and "1", because GetByteSamples expands them.
            /// Must run after the missing and duplicated group checks, so every name resolves to one group.
            /// </summary>
            private static void CheckGroupCycles(GroupToken[] namedGroups)
            {
                var byName = namedGroups.ToDictionary(g => g.GroupName!);
                var finished = new HashSet<string>();
                var path = new List<string>();

                IEnumerable<string> References(GroupToken group)
                {
                    foreach (var token in group.Tokens)
                    {
                        if (token.TokenType == TokenType.GroupName)
                            yield return ((GroupNameToken)token).Name;
                        else if (token.TokenType == TokenType.Byte || token.TokenType == TokenType.String)
                        {
                            yield return "0";
                            yield return "1";
                        }
                    }
                }

                void Visit(string name)
                {
                    if (finished.Contains(name) || !byName.TryGetValue(name, out var group))
                        return;

                    int index = path.IndexOf(name);

                    if (index >= 0)
                    {
                        string cycle = string.Join(" -> ", path.Skip(index).Append(name));
                        throw new InvalidGroupException($"Recursive group reference: {cycle}");
                    }

                    path.Add(name);

                    foreach (var reference in References(group))
                        Visit(reference);

                    path.RemoveAt(path.Count - 1);
                    finished.Add(name);
                }

                foreach (var group in namedGroups)
                    Visit(group.GroupName!);
            }
            /// <summary>
            /// The number of samples ToSamples generates, computed without generating them, so that an
            /// SDL too long for the device can be refused before a huge repeat count hangs the GUI or
            /// runs it out of memory (F185). Saturates at long.MaxValue.
            /// </summary>
            public long SampleCount()
            {
                var namedGroups = NamedGroups;
                var groupLengths = new Dictionary<GroupToken, long>();
                long count = 0;

                foreach (var token in Tokens)
                {
                    // Named groups are definitions, which generate nothing until referenced, as in ToSamples
                    if (token.TokenType == TokenType.Group && !string.IsNullOrWhiteSpace(((GroupToken)token).GroupName))
                        continue;

                    count = SaturatingAdd(count, TokenLength(token, namedGroups, groupLengths));
                }

                return count;
            }

            // A token's sample count; GroupLengths remembers each group's, so a group referenced many times is counted once
            private static long TokenLength(IToken Token, GroupToken[] NamedGroups, Dictionary<GroupToken, long> GroupLengths)
            {
                switch (Token.TokenType)
                {
                    case TokenType.Value:
                        return ((ValueToken)Token).Value;
                    case TokenType.Byte:
                        return ByteLength(((ByteToken)Token).Value, NamedGroups, GroupLengths);
                    case TokenType.String:
                        {
                            long count = 0;

                            foreach (byte b in Encoding.ASCII.GetBytes(UnescapeString(((StringToken)Token).Value)))
                                count = SaturatingAdd(count, ByteLength(b, NamedGroups, GroupLengths));

                            return count;
                        }
                    case TokenType.GroupName:
                        {
                            var name = ((GroupNameToken)Token).Name;
                            var group = NamedGroups.FirstOrDefault(g => g.GroupName == name);

                            if (group == null)
                                throw new MissingGroupException($"Cannot find a group named \"{name}\".");

                            return GroupLength(group, NamedGroups, GroupLengths);
                        }
                    case TokenType.Group:
                        return GroupLength((GroupToken)Token, NamedGroups, GroupLengths);
                    default:
                        return 0;
                }
            }

            private static long GroupLength(GroupToken Group, GroupToken[] NamedGroups, Dictionary<GroupToken, long> GroupLengths)
            {
                if (GroupLengths.TryGetValue(Group, out long known))
                    return known;

                long body = 0;

                foreach (var token in Group.Tokens)
                    body = SaturatingAdd(body, TokenLength(token, NamedGroups, GroupLengths));

                // A repeat count that parsed as negative (a hex count with the top bit set) runs no passes in GetSamples
                long length = SaturatingMultiply(body, Math.Max(Group.Repeats, 0));
                GroupLengths[Group] = length;
                return length;
            }

            // A byte is eight bits, each the length of group "0" or "1", as GetByteSamples expands it. The bit order does not
            // change the count
            private static long ByteLength(byte Value, GroupToken[] NamedGroups, Dictionary<GroupToken, long> GroupLengths)
            {
                var zeroGroup = NamedGroups.FirstOrDefault(g => g.GroupName == "0");
                var oneGroup = NamedGroups.FirstOrDefault(g => g.GroupName == "1");

                if (zeroGroup == null || oneGroup == null)
                    throw new MissingGroupException("Found byte/string value but groups \"0\"/\"1\" are missing.");

                int ones = System.Numerics.BitOperations.PopCount(Value);

                return SaturatingAdd(SaturatingMultiply(GroupLength(oneGroup, NamedGroups, GroupLengths), ones),
                    SaturatingMultiply(GroupLength(zeroGroup, NamedGroups, GroupLengths), 8 - ones));
            }

            // Both are never negative
            private static long SaturatingAdd(long A, long B)
            {
                return A > long.MaxValue - B ? long.MaxValue : A + B;
            }

            private static long SaturatingMultiply(long A, long B)
            {
                if (A == 0 || B == 0)
                    return 0;

                return A > long.MaxValue / B ? long.MaxValue : A * B;
            }

            /// <summary>
            /// Generates the samples. An SDL that would generate more than MaxSamples is refused with a
            /// SampleLimitException before any sample is generated (F185).
            /// </summary>
            public bool[] ToSamples(bool? InitialValue = null, int MaxSamples = int.MaxValue)
            {
                // No array can hold more than Array.MaxLength
                int limit = Math.Min(MaxSamples, Array.MaxLength);
                long count = SampleCount();

                if (count > limit)
                {
                    string length = count == long.MaxValue ? "more samples than can be counted" : $"{count:n0} samples";
                    throw new SampleLimitException($"The signal has {length}, more than the {limit:n0} allowed.");
                }

                bool currentState = InitialValue ?? (this.InitialValue ?? false);
                var namedGroups = NamedGroups;
                List<bool> samples = new List<bool>();

                foreach (var token in Tokens)
                {
                    switch(token.TokenType) 
                    {
                        case TokenType.Value:
                            samples.AddRange(GetSamples((ValueToken)token, ref currentState));
                            break;
                        case TokenType.Byte:
                            samples.AddRange(GetSamples((ByteToken)token, namedGroups, ref currentState));
                            break;
                        case TokenType.String:
                            samples.AddRange(GetSamples((StringToken)token, namedGroups, ref currentState));
                            break;
                        case TokenType.GroupName:
                            samples.AddRange(GetSamples((GroupNameToken)token, namedGroups, ref currentState));
                            break;
                        case TokenType.Group:

                            var group = (GroupToken)token;

                            if (!string.IsNullOrWhiteSpace(group.GroupName))
                                continue;

                            samples.AddRange(GetSamples(group, namedGroups, ref currentState));
                            break;

                    }
                }

                return samples.ToArray();
            }
        }

        #region Exceptions
        public class MissingGroupException : Exception 
        {
            public MissingGroupException(string message) : base(message) { }
        }
        public class DuplicatedGroupException : Exception
        {
            public DuplicatedGroupException(string message) : base(message) { }
        }
        public class InvalidTokenException : Exception 
        {
            public InvalidTokenException(string message) : base(message) { }
        }
        public class InvalidGroupException : Exception
        {
            public InvalidGroupException(string message) : base(message) { }
        }
        public class InvalidNumberException : Exception
        {
            public InvalidNumberException(string message) : base(message) { }
        }
        // An SDL longer than the caller allows (F185)
        public class SampleLimitException : Exception
        {
            public SampleLimitException(string message) : base(message) { }
        }
        #endregion
    }
}
