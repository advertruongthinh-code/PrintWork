using System;
using System.Collections.Generic;
using PrintWork.Core.Contracts;

namespace PrintWork.Core.Filtering
{
    public sealed class FilterParseResult
    {
        private FilterParseResult(bool isSuccess, ParsedFilterNode? node, string? errorKey)
        {
            IsSuccess = isSuccess;
            Node = node;
            ErrorKey = errorKey;
        }

        public bool IsSuccess { get; }
        public ParsedFilterNode? Node { get; }
        public string? ErrorKey { get; }

        public static FilterParseResult Success(ParsedFilterNode node) => new(true, node, null);
        public static FilterParseResult Failure(string errorKey) => new(false, null, errorKey);
    }

    public static class FilterExpressionParser
    {
        private enum TokenKind
        {
            Word,
            Quoted,
            LParen,
            RParen,
            And,
            Or,
            Not,
            Blank,
        }

        private sealed class Token
        {
            public Token(TokenKind kind, string text)
            {
                Kind = kind;
                Text = text;
            }

            public TokenKind Kind { get; }
            public string Text { get; }
        }

        public static FilterParseResult Parse(string? expression, FilterColumnDataType dataType)
        {
            if (string.IsNullOrWhiteSpace(expression))
            {
                return FilterParseResult.Failure(LocalizationKeys.FilterErrInvalidSyntax);
            }

            if (!TryTokenize(expression!, out List<Token> tokens, out string? lexError))
            {
                return FilterParseResult.Failure(lexError!);
            }

            if (tokens.Count == 0)
            {
                return FilterParseResult.Failure(LocalizationKeys.FilterErrInvalidSyntax);
            }

            int pos = 0;
            FilterParseResult parsed = ParseOr(tokens, ref pos, dataType);
            if (!parsed.IsSuccess)
            {
                return parsed;
            }

            if (pos < tokens.Count)
            {
                return FilterParseResult.Failure(LocalizationKeys.FilterErrInvalidSyntax);
            }

            return parsed;
        }

        private static FilterParseResult ParseOr(List<Token> tokens, ref int pos, FilterColumnDataType dataType)
        {
            FilterParseResult left = ParseAnd(tokens, ref pos, dataType);
            if (!left.IsSuccess)
            {
                return left;
            }

            ParsedFilterNode node = left.Node!;
            while (pos < tokens.Count && tokens[pos].Kind == TokenKind.Or)
            {
                pos++;
                if (pos >= tokens.Count)
                {
                    return FilterParseResult.Failure(LocalizationKeys.FilterErrInvalidSyntax);
                }
                FilterParseResult right = ParseAnd(tokens, ref pos, dataType);
                if (!right.IsSuccess)
                {
                    return right;
                }
                node = new OrFilterNode(node, right.Node!);
            }

            return FilterParseResult.Success(node);
        }

        private static FilterParseResult ParseAnd(List<Token> tokens, ref int pos, FilterColumnDataType dataType)
        {
            FilterParseResult left = ParseNot(tokens, ref pos, dataType);
            if (!left.IsSuccess)
            {
                return left;
            }

            ParsedFilterNode node = left.Node!;
            while (pos < tokens.Count && tokens[pos].Kind == TokenKind.And)
            {
                pos++;
                if (pos >= tokens.Count)
                {
                    return FilterParseResult.Failure(LocalizationKeys.FilterErrInvalidSyntax);
                }
                FilterParseResult right = ParseNot(tokens, ref pos, dataType);
                if (!right.IsSuccess)
                {
                    return right;
                }
                node = new AndFilterNode(node, right.Node!);
            }

            return FilterParseResult.Success(node);
        }

        private static FilterParseResult ParseNot(List<Token> tokens, ref int pos, FilterColumnDataType dataType)
        {
            if (pos < tokens.Count && tokens[pos].Kind == TokenKind.Not)
            {
                pos++;
                if (pos >= tokens.Count)
                {
                    return FilterParseResult.Failure(LocalizationKeys.FilterErrInvalidSyntax);
                }

                if (tokens[pos].Kind == TokenKind.Blank)
                {
                    pos++;
                    return FilterParseResult.Success(new LeafFilterNode { Operator = FilterOperator.IsNotBlank });
                }

                FilterParseResult inner = ParseNot(tokens, ref pos, dataType);
                if (!inner.IsSuccess)
                {
                    return inner;
                }
                return FilterParseResult.Success(new NotFilterNode(inner.Node!));
            }

            return ParsePrimary(tokens, ref pos, dataType);
        }

        private static FilterParseResult ParsePrimary(List<Token> tokens, ref int pos, FilterColumnDataType dataType)
        {
            if (pos >= tokens.Count)
            {
                return FilterParseResult.Failure(LocalizationKeys.FilterErrInvalidSyntax);
            }

            Token current = tokens[pos];
            if (current.Kind == TokenKind.LParen)
            {
                pos++;
                FilterParseResult inner = ParseOr(tokens, ref pos, dataType);
                if (!inner.IsSuccess)
                {
                    return inner;
                }
                if (pos >= tokens.Count || tokens[pos].Kind != TokenKind.RParen)
                {
                    return FilterParseResult.Failure(LocalizationKeys.FilterErrInvalidSyntax);
                }
                pos++;
                return inner;
            }

            if (current.Kind == TokenKind.Blank)
            {
                pos++;
                return FilterParseResult.Success(new LeafFilterNode { Operator = FilterOperator.IsBlank });
            }

            if (current.Kind == TokenKind.RParen ||
                current.Kind == TokenKind.And ||
                current.Kind == TokenKind.Or)
            {
                return FilterParseResult.Failure(LocalizationKeys.FilterErrInvalidSyntax);
            }

            var clauseParts = new List<Token>();
            while (pos < tokens.Count)
            {
                Token tk = tokens[pos];
                if (tk.Kind == TokenKind.And ||
                    tk.Kind == TokenKind.Or ||
                    tk.Kind == TokenKind.RParen ||
                    tk.Kind == TokenKind.LParen)
                {
                    break;
                }
                if (tk.Kind == TokenKind.Not || tk.Kind == TokenKind.Blank)
                {
                    if (clauseParts.Count > 0)
                    {
                        break;
                    }
                }
                clauseParts.Add(tk);
                pos++;
            }

            if (clauseParts.Count == 0)
            {
                return FilterParseResult.Failure(LocalizationKeys.FilterErrInvalidSyntax);
            }

            return ParseLeafClause(clauseParts, dataType);
        }

        private static FilterParseResult ParseLeafClause(List<Token> parts, FilterColumnDataType dataType)
        {
            if (parts.Count == 1 && parts[0].Kind == TokenKind.Quoted)
            {
                return BuildDefaultLiteralNode(parts[0].Text, dataType, allowWildcard: false);
            }

            string combined = string.Join(" ", ConvertToStrings(parts)).Trim();
            if (combined.Length == 0)
            {
                return FilterParseResult.Failure(LocalizationKeys.FilterErrInvalidSyntax);
            }

            string opPrefix = string.Empty;
            string operand = combined;
            string[] prefixes = { "!=", "<>", ">=", "<=", ">", "<", "=" };
            foreach (string prefix in prefixes)
            {
                if (combined.StartsWith(prefix, StringComparison.Ordinal))
                {
                    opPrefix = prefix;
                    operand = combined.Substring(prefix.Length).Trim();
                    break;
                }
            }

            if (opPrefix.Length > 0)
            {
                if (operand.Length == 0)
                {
                    return FilterParseResult.Failure(LocalizationKeys.FilterErrInvalidSyntax);
                }
                operand = UnwrapQuotesIfSingle(operand);
                return BuildComparisonNode(opPrefix, operand, dataType);
            }

            int rangeIdx = combined.IndexOf("..", StringComparison.Ordinal);
            if (rangeIdx >= 0 && (dataType == FilterColumnDataType.Number || dataType == FilterColumnDataType.Date))
            {
                string leftRaw = UnwrapQuotesIfSingle(combined.Substring(0, rangeIdx).Trim());
                string rightRaw = UnwrapQuotesIfSingle(combined.Substring(rangeIdx + 2).Trim());
                if (leftRaw.Length == 0 || rightRaw.Length == 0)
                {
                    return FilterParseResult.Failure(LocalizationKeys.FilterErrInvalidSyntax);
                }
                return BuildBetweenNode(leftRaw, rightRaw, dataType);
            }

            return BuildDefaultLiteralNode(combined, dataType, allowWildcard: dataType == FilterColumnDataType.Text);
        }

        private static FilterParseResult BuildComparisonNode(string opPrefix, string operand, FilterColumnDataType dataType)
        {
            if (dataType == FilterColumnDataType.Text)
            {
                FilterOperator textOp = opPrefix switch
                {
                    "=" => FilterOperator.Equals,
                    "!=" or "<>" => FilterOperator.NotEquals,
                    _ => FilterOperator.Contains,
                };
                if (opPrefix is ">" or ">=" or "<" or "<=")
                {
                    return FilterParseResult.Failure(LocalizationKeys.FilterErrUnsupportedOperator);
                }
                return FilterParseResult.Success(new LeafFilterNode { Operator = textOp, TextValue = operand });
            }

            if (dataType == FilterColumnDataType.Enum)
            {
                if (opPrefix is "=" or "!=" or "<>")
                {
                    return FilterParseResult.Success(new LeafFilterNode
                    {
                        Operator = opPrefix == "=" ? FilterOperator.Equals : FilterOperator.NotEquals,
                        TextValue = operand,
                    });
                }
                return FilterParseResult.Failure(LocalizationKeys.FilterErrUnsupportedOperator);
            }

            if (dataType == FilterColumnDataType.Number)
            {
                if (!FilterValueHelper.TryParseDecimalInput(operand, out decimal num))
                {
                    return FilterParseResult.Failure(LocalizationKeys.FilterErrInvalidNumber);
                }
                FilterOperator numOp = opPrefix switch
                {
                    "=" => FilterOperator.Equals,
                    "!=" or "<>" => FilterOperator.NotEquals,
                    ">" => FilterOperator.GreaterThan,
                    ">=" => FilterOperator.GreaterOrEqual,
                    "<" => FilterOperator.LessThan,
                    "<=" => FilterOperator.LessOrEqual,
                    _ => FilterOperator.Equals,
                };
                return FilterParseResult.Success(new LeafFilterNode { Operator = numOp, Number1 = num });
            }

            if (!FilterValueHelper.TryParseVietnamDate(operand, out DateTimeOffset dt, out bool hasTime))
            {
                return FilterParseResult.Failure(LocalizationKeys.FilterErrInvalidDate);
            }
            FilterOperator dateOp = opPrefix switch
            {
                "=" => FilterOperator.OnDay,
                "!=" or "<>" => FilterOperator.NotOnDay,
                ">" => FilterOperator.After,
                ">=" => FilterOperator.OnOrAfter,
                "<" => FilterOperator.Before,
                "<=" => FilterOperator.OnOrBefore,
                _ => FilterOperator.OnDay,
            };
            return FilterParseResult.Success(new LeafFilterNode
            {
                Operator = dateOp,
                Date1 = dt,
                Date1HasTime = hasTime,
            });
        }

        private static FilterParseResult BuildBetweenNode(string leftRaw, string rightRaw, FilterColumnDataType dataType)
        {
            if (dataType == FilterColumnDataType.Number)
            {
                if (!FilterValueHelper.TryParseDecimalInput(leftRaw, out decimal min) ||
                    !FilterValueHelper.TryParseDecimalInput(rightRaw, out decimal max))
                {
                    return FilterParseResult.Failure(LocalizationKeys.FilterErrInvalidNumber);
                }
                if (min > max)
                {
                    return FilterParseResult.Failure(LocalizationKeys.FilterErrReversedRange);
                }
                return FilterParseResult.Success(new LeafFilterNode
                {
                    Operator = FilterOperator.Between,
                    Number1 = min,
                    Number2 = max,
                });
            }

            if (!FilterValueHelper.TryParseVietnamDate(leftRaw, out DateTimeOffset d1, out bool t1) ||
                !FilterValueHelper.TryParseVietnamDate(rightRaw, out DateTimeOffset d2, out bool t2))
            {
                return FilterParseResult.Failure(LocalizationKeys.FilterErrInvalidDate);
            }

            DateTimeOffset start = t1 ? d1 : FilterValueHelper.StartOfVietnamDay(d1);
            DateTimeOffset end = t2 ? d2 : FilterValueHelper.EndOfVietnamDay(d2);
            if (start > end)
            {
                return FilterParseResult.Failure(LocalizationKeys.FilterErrReversedRange);
            }

            return FilterParseResult.Success(new LeafFilterNode
            {
                Operator = FilterOperator.Between,
                Date1 = start,
                Date2 = end,
                Date1HasTime = t1,
                Date2HasTime = t2,
            });
        }

        private static FilterParseResult BuildDefaultLiteralNode(string literal, FilterColumnDataType dataType, bool allowWildcard)
        {
            switch (dataType)
            {
                case FilterColumnDataType.Text:
                    bool isWild = allowWildcard && (literal.IndexOf('*') >= 0 || literal.IndexOf('?') >= 0);
                    return FilterParseResult.Success(new LeafFilterNode
                    {
                        Operator = isWild ? FilterOperator.Wildcard : FilterOperator.Contains,
                        TextValue = literal,
                    });
                case FilterColumnDataType.Enum:
                    return FilterParseResult.Success(new LeafFilterNode
                    {
                        Operator = FilterOperator.Equals,
                        TextValue = literal,
                    });
                case FilterColumnDataType.Number:
                    if (!FilterValueHelper.TryParseDecimalInput(literal, out decimal num))
                    {
                        return FilterParseResult.Failure(LocalizationKeys.FilterErrInvalidNumber);
                    }
                    return FilterParseResult.Success(new LeafFilterNode
                    {
                        Operator = FilterOperator.Equals,
                        Number1 = num,
                    });
                case FilterColumnDataType.Date:
                    if (!FilterValueHelper.TryParseVietnamDate(literal, out DateTimeOffset dt, out bool hasTime))
                    {
                        return FilterParseResult.Failure(LocalizationKeys.FilterErrInvalidDate);
                    }
                    return FilterParseResult.Success(new LeafFilterNode
                    {
                        Operator = FilterOperator.OnDay,
                        Date1 = dt,
                        Date1HasTime = hasTime,
                    });
                default:
                    return FilterParseResult.Failure(LocalizationKeys.FilterErrInvalidSyntax);
            }
        }

        private static bool TryTokenize(string input, out List<Token> tokens, out string? errorKey)
        {
            tokens = new List<Token>();
            errorKey = null;
            int i = 0;
            while (i < input.Length)
            {
                char ch = input[i];
                if (char.IsWhiteSpace(ch))
                {
                    i++;
                    continue;
                }
                if (ch == '(')
                {
                    tokens.Add(new Token(TokenKind.LParen, "("));
                    i++;
                    continue;
                }
                if (ch == ')')
                {
                    tokens.Add(new Token(TokenKind.RParen, ")"));
                    i++;
                    continue;
                }
                if (ch == '"')
                {
                    i++;
                    int start = i;
                    while (i < input.Length && input[i] != '"')
                    {
                        i++;
                    }
                    if (i >= input.Length)
                    {
                        errorKey = LocalizationKeys.FilterErrUnclosedQuote;
                        return false;
                    }
                    string quoted = input.Substring(start, i - start);
                    tokens.Add(new Token(TokenKind.Quoted, quoted));
                    i++;
                    continue;
                }

                int wordStart = i;
                while (i < input.Length && !char.IsWhiteSpace(input[i]) && input[i] != '(' && input[i] != ')' && input[i] != '"')
                {
                    i++;
                }
                string word = input.Substring(wordStart, i - wordStart);
                string norm = VietnameseTextNormalizer.Normalize(word);
                if (norm == "and" || norm == "va")
                {
                    tokens.Add(new Token(TokenKind.And, word));
                }
                else if (norm == "or" || norm == "hoac")
                {
                    tokens.Add(new Token(TokenKind.Or, word));
                }
                else if (norm == "not" || norm == "khong")
                {
                    tokens.Add(new Token(TokenKind.Not, word));
                }
                else if (norm == "blank" || norm == "null" || norm == "empty" || norm == "trong")
                {
                    tokens.Add(new Token(TokenKind.Blank, word));
                }
                else
                {
                    tokens.Add(new Token(TokenKind.Word, word));
                }
            }

            return true;
        }

        private static string[] ConvertToStrings(List<Token> parts)
        {
            string[] arr = new string[parts.Count];
            for (int i = 0; i < parts.Count; i++)
            {
                arr[i] = parts[i].Text;
            }
            return arr;
        }

        private static string UnwrapQuotesIfSingle(string value)
        {
            if (value.Length >= 2 && value[0] == '"' && value[value.Length - 1] == '"')
            {
                return value.Substring(1, value.Length - 2);
            }
            return value;
        }
    }
}
