namespace Sherlock.MCP.Runtime.SourceLink;

internal static class CSharpMemberScanner
{
    private const int MaxInterpolationDepth = 64;

    internal readonly record struct Span(int Start, int End);

    public static List<Span> Scan(string source)
    {
        var members = new List<Span>();
        if (source.Length == 0) return members;

        var parser = new Parser(source, members);
        parser.Parse();
        return members;
    }

    private enum TokenKind
    {
        EndOfFile,
        Identifier,
        VerbatimIdentifier,
        OpenBrace,
        CloseBrace,
        OpenParen,
        CloseParen,
        OpenBracket,
        CloseBracket,
        Semicolon,
        Equals,
        Arrow,
        Star,
        DocComment,
        Directive,
        Other
    }

    private readonly record struct Token(TokenKind Kind, int Start, int End);

    private enum ScopeKind
    {
        TopLevel,
        Namespace,
        TypeBody
    }

    private readonly record struct Scope(ScopeKind Kind, bool IsNamedExtension);

    private enum DeclKind
    {
        Unknown,
        Namespace,
        Type,
        Enum,
        Delegate,
        ExtensionBlock
    }

    private struct DeclState
    {
        public int DocStart;
        public int DeclStart;
        public DeclKind Kind;
        public bool HasHeaderToken;
        public bool AllTypeModifiers;
        public bool HasEventKeyword;
        public bool HasParen;
        public bool LastHeaderWasCloseParen;
        public bool SawWhereAfterParen;
        public bool HasTypeName;
        public bool IsNamedExtension;

        public static DeclState Empty => new()
        {
            DocStart = -1,
            DeclStart = -1,
            AllTypeModifiers = true
        };

        public readonly int EffectiveStart => DocStart != -1 ? DocStart : DeclStart;
    }

    private readonly record struct IfFrame(
        int ScopeCount,
        int EntryMemberCount,
        DeclState EntryDecl,
        Scope[]? FirstBranchScopes,
        bool HasFirstBranchEnd,
        int OpenDeclStart);

    private readonly record struct BodyIfFrame(int EntryDepth, int FirstBranchEndDepth, bool HasFirstBranchEnd);

    private static bool IsLineBreak(char c) => c is '\r' or '\n' or '\u0085' or '\u2028' or '\u2029';

    private static bool IsIdentStart(char c) => char.IsLetter(c) || c == '_';

    private static bool IsIdentPart(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static bool IsTypeModifier(ReadOnlySpan<char> text) =>
        text.SequenceEqual("public") ||
        text.SequenceEqual("private") ||
        text.SequenceEqual("protected") ||
        text.SequenceEqual("internal") ||
        text.SequenceEqual("static") ||
        text.SequenceEqual("abstract") ||
        text.SequenceEqual("sealed") ||
        text.SequenceEqual("partial") ||
        text.SequenceEqual("readonly") ||
        text.SequenceEqual("ref") ||
        text.SequenceEqual("unsafe") ||
        text.SequenceEqual("new") ||
        text.SequenceEqual("file");

    private static ReadOnlySpan<char> DirectiveName(ReadOnlySpan<char> directive, out ReadOnlySpan<char> remainder)
    {
        var i = 1;
        while (i < directive.Length && char.IsWhiteSpace(directive[i])) i++;
        var start = i;
        while (i < directive.Length && IsIdentPart(directive[i])) i++;
        remainder = directive[i..];
        return directive[start..i];
    }

    private static bool IsFalseCondition(ReadOnlySpan<char> remainder)
    {
        var commentIndex = remainder.IndexOf("//");
        if (commentIndex >= 0) remainder = remainder[..commentIndex];
        var blockIndex = remainder.IndexOf("/*");
        if (blockIndex >= 0) remainder = remainder[..blockIndex];
        return remainder.Trim().SequenceEqual("false");
    }

    private ref struct Lexer(ReadOnlySpan<char> source)
    {
        private readonly ReadOnlySpan<char> _source = source;
        private int _pos = 0;
        private bool _atLineStart = true;
        private int _interpolationDepth = 0;

        public Token NextToken()
        {
            while (_pos < _source.Length)
            {
                var c = _source[_pos];
                if (IsLineBreak(c))
                {
                    if (c == '\r' && _pos + 1 < _source.Length && _source[_pos + 1] == '\n') _pos += 2;
                    else _pos++;
                    _atLineStart = true;
                    continue;
                }

                if (char.IsWhiteSpace(c))
                {
                    _pos++;
                    continue;
                }

                if (c == '#' && _atLineStart)
                {
                    _atLineStart = false;
                    var start = _pos;
                    SkipToEndOfLine();
                    return new Token(TokenKind.Directive, start, _pos);
                }

                if (c == '/' && _pos + 1 < _source.Length)
                {
                    var next = _source[_pos + 1];
                    if (next == '/')
                    {
                        _atLineStart = false;
                        var start = _pos;
                        var isDoc = _pos + 2 < _source.Length && _source[_pos + 2] == '/' &&
                            (_pos + 3 >= _source.Length || _source[_pos + 3] != '/');
                        SkipToEndOfLine();
                        if (isDoc) return new Token(TokenKind.DocComment, start, _pos);
                        continue;
                    }

                    if (next == '*')
                    {
                        _atLineStart = false;
                        var start = _pos;
                        var isDoc = _pos + 3 < _source.Length && _source[_pos + 2] == '*' &&
                            _source[_pos + 3] != '*' && _source[_pos + 3] != '/';
                        SkipBlockComment();
                        if (isDoc) return new Token(TokenKind.DocComment, start, _pos);
                        continue;
                    }
                }

                break;
            }

            if (_pos >= _source.Length)
                return new Token(TokenKind.EndOfFile, _pos, _pos);

            _atLineStart = false;
            var tokenStart = _pos;
            var ch = _source[_pos];

            switch (ch)
            {
                case '{': _pos++; return new Token(TokenKind.OpenBrace, tokenStart, _pos);
                case '}': _pos++; return new Token(TokenKind.CloseBrace, tokenStart, _pos);
                case '(': _pos++; return new Token(TokenKind.OpenParen, tokenStart, _pos);
                case ')': _pos++; return new Token(TokenKind.CloseParen, tokenStart, _pos);
                case '[': _pos++; return new Token(TokenKind.OpenBracket, tokenStart, _pos);
                case ']': _pos++; return new Token(TokenKind.CloseBracket, tokenStart, _pos);
                case ';': _pos++; return new Token(TokenKind.Semicolon, tokenStart, _pos);
                case '*':
                    if (_pos + 1 < _source.Length && _source[_pos + 1] == '=')
                    {
                        _pos += 2;
                        return new Token(TokenKind.Other, tokenStart, _pos);
                    }
                    _pos++;
                    return new Token(TokenKind.Star, tokenStart, _pos);
                case '=':
                    if (_pos + 1 < _source.Length)
                    {
                        if (_source[_pos + 1] == '>')
                        {
                            _pos += 2;
                            return new Token(TokenKind.Arrow, tokenStart, _pos);
                        }
                        if (_source[_pos + 1] == '=')
                        {
                            _pos += 2;
                            return new Token(TokenKind.Other, tokenStart, _pos);
                        }
                    }
                    _pos++;
                    return new Token(TokenKind.Equals, tokenStart, _pos);
                case '!':
                case '<':
                case '>':
                case '+':
                case '-':
                case '/':
                case '%':
                case '&':
                case '|':
                case '^':
                    if (_pos + 1 < _source.Length && _source[_pos + 1] == '=')
                    {
                        _pos += 2;
                        return new Token(TokenKind.Other, tokenStart, _pos);
                    }
                    _pos++;
                    return new Token(TokenKind.Other, tokenStart, _pos);
                case '?':
                    if (_pos + 2 < _source.Length && _source[_pos + 1] == '?' && _source[_pos + 2] == '=')
                    {
                        _pos += 3;
                        return new Token(TokenKind.Other, tokenStart, _pos);
                    }
                    _pos++;
                    return new Token(TokenKind.Other, tokenStart, _pos);
                case '\'':
                    ReadCharLiteral();
                    return new Token(TokenKind.Other, tokenStart, _pos);
                case '"':
                    ReadStringStartingAtQuote();
                    return new Token(TokenKind.Other, tokenStart, _pos);
                case '@':
                    if (_pos + 1 < _source.Length)
                    {
                        if (_source[_pos + 1] == '"')
                        {
                            ReadVerbatimString();
                            return new Token(TokenKind.Other, tokenStart, _pos);
                        }
                        if (_source[_pos + 1] == '$' && _pos + 2 < _source.Length && _source[_pos + 2] == '"')
                        {
                            ReadInterpolatedVerbatimString();
                            return new Token(TokenKind.Other, tokenStart, _pos);
                        }
                        if (IsIdentStart(_source[_pos + 1]))
                        {
                            _pos += 2;
                            while (_pos < _source.Length && IsIdentPart(_source[_pos])) _pos++;
                            return new Token(TokenKind.VerbatimIdentifier, tokenStart, _pos);
                        }
                    }
                    _pos++;
                    return new Token(TokenKind.Other, tokenStart, _pos);
                case '$':
                    if (TryReadInterpolatedOrRawString())
                        return new Token(TokenKind.Other, tokenStart, _pos);
                    _pos++;
                    return new Token(TokenKind.Other, tokenStart, _pos);
            }

            if (IsIdentStart(ch))
            {
                _pos++;
                while (_pos < _source.Length && IsIdentPart(_source[_pos])) _pos++;
                return new Token(TokenKind.Identifier, tokenStart, _pos);
            }

            _pos++;
            return new Token(TokenKind.Other, tokenStart, _pos);
        }

        private void SkipToEndOfLine()
        {
            while (_pos < _source.Length && !IsLineBreak(_source[_pos])) _pos++;
        }

        private void SkipBlockComment()
        {
            _pos += 2;
            while (_pos < _source.Length)
            {
                if (_source[_pos] == '*' && _pos + 1 < _source.Length && _source[_pos + 1] == '/')
                {
                    _pos += 2;
                    return;
                }
                _pos++;
            }
        }

        private void ReadCharLiteral()
        {
            _pos++;
            while (_pos < _source.Length)
            {
                var c = _source[_pos];
                if (c == '\\')
                {
                    _pos += Math.Min(2, _source.Length - _pos);
                    continue;
                }
                if (c == '\'')
                {
                    _pos++;
                    return;
                }
                if (IsLineBreak(c)) return;
                _pos++;
            }
        }

        private void ReadStringStartingAtQuote()
        {
            var quotes = CountConsecutive('"');
            if (quotes >= 3)
                ReadRawString(dollarCount: 0, quoteCount: quotes);
            else
                ReadRegularString();
        }

        private bool TryReadInterpolatedOrRawString()
        {
            var dollars = CountConsecutive('$');
            var afterDollars = _pos + dollars;
            if (afterDollars >= _source.Length) return false;

            if (dollars == 1 && _source[afterDollars] == '@' &&
                afterDollars + 1 < _source.Length && _source[afterDollars + 1] == '"')
            {
                ReadInterpolatedVerbatimString();
                return true;
            }

            if (_source[afterDollars] != '"') return false;

            var quotes = CountConsecutiveAt(afterDollars, '"');
            if (quotes >= 3)
            {
                _pos = afterDollars;
                ReadRawString(dollarCount: dollars, quoteCount: quotes);
                return true;
            }

            if (dollars == 1)
            {
                ReadInterpolatedRegularString();
                return true;
            }

            return false;
        }

        private void ReadRegularString()
        {
            _pos++;
            while (_pos < _source.Length)
            {
                var c = _source[_pos];
                if (c == '\\')
                {
                    _pos += Math.Min(2, _source.Length - _pos);
                    continue;
                }
                if (c == '"')
                {
                    _pos++;
                    return;
                }
                if (IsLineBreak(c)) return;
                _pos++;
            }
        }

        private void ReadVerbatimString()
        {
            _pos += 2;
            while (_pos < _source.Length)
            {
                if (_source[_pos] == '"')
                {
                    if (_pos + 1 < _source.Length && _source[_pos + 1] == '"')
                    {
                        _pos += 2;
                        continue;
                    }
                    _pos++;
                    return;
                }
                _pos++;
            }
        }

        private void ReadInterpolatedRegularString()
        {
            _pos += 2;
            while (_pos < _source.Length)
            {
                var c = _source[_pos];
                if (c == '\\')
                {
                    _pos += Math.Min(2, _source.Length - _pos);
                    continue;
                }
                if (c == '"')
                {
                    _pos++;
                    return;
                }
                if (c == '{')
                {
                    if (_pos + 1 < _source.Length && _source[_pos + 1] == '{')
                    {
                        _pos += 2;
                        continue;
                    }
                    _pos++;
                    SkipInterpolationHole(dollarCount: 1, verbatim: false, raw: false);
                    continue;
                }
                if (c == '}')
                {
                    if (_pos + 1 < _source.Length && _source[_pos + 1] == '}')
                    {
                        _pos += 2;
                        continue;
                    }
                    _pos++;
                    continue;
                }
                if (IsLineBreak(c)) return;
                _pos++;
            }
        }

        private void ReadInterpolatedVerbatimString()
        {
            _pos += 3;
            while (_pos < _source.Length)
            {
                var c = _source[_pos];
                if (c == '"')
                {
                    if (_pos + 1 < _source.Length && _source[_pos + 1] == '"')
                    {
                        _pos += 2;
                        continue;
                    }
                    _pos++;
                    return;
                }
                if (c == '{')
                {
                    if (_pos + 1 < _source.Length && _source[_pos + 1] == '{')
                    {
                        _pos += 2;
                        continue;
                    }
                    _pos++;
                    SkipInterpolationHole(dollarCount: 1, verbatim: true, raw: false);
                    continue;
                }
                if (c == '}')
                {
                    if (_pos + 1 < _source.Length && _source[_pos + 1] == '}')
                    {
                        _pos += 2;
                        continue;
                    }
                    _pos++;
                    continue;
                }
                _pos++;
            }
        }

        private void ReadRawString(int dollarCount, int quoteCount)
        {
            _pos += quoteCount;
            while (_pos < _source.Length)
            {
                var c = _source[_pos];
                if (c == '"')
                {
                    var run = CountConsecutive('"');
                    _pos += run;
                    if (run >= quoteCount) return;
                    continue;
                }
                if (c == '{' && dollarCount > 0)
                {
                    var run = CountConsecutive('{');
                    _pos += run;
                    if (run >= dollarCount)
                        SkipInterpolationHole(dollarCount, verbatim: false, raw: true);
                    continue;
                }
                _pos++;
            }
        }

        private void SkipInterpolationHole(int dollarCount, bool verbatim, bool raw)
        {
            if (_interpolationDepth >= MaxInterpolationDepth) return;
            _interpolationDepth++;
            try
            {
                var braceDepth = 0;
                var parenDepth = 0;
                var bracketDepth = 0;

                while (_pos < _source.Length)
                {
                    var c = _source[_pos];
                    if (braceDepth == 0 && parenDepth == 0 && bracketDepth == 0)
                    {
                        if (c == '}')
                        {
                            if (!raw)
                            {
                                _pos++;
                                return;
                            }

                            var run = CountConsecutive('}');
                            if (run >= dollarCount)
                            {
                                _pos += dollarCount;
                                return;
                            }
                            _pos += run;
                            continue;
                        }

                        if (c == ':' && (_pos + 1 >= _source.Length || _source[_pos + 1] != ':'))
                        {
                            _pos++;
                            SkipFormatSpecifier(dollarCount, verbatim, raw);
                            return;
                        }
                    }

                    switch (c)
                    {
                        case '/':
                            if (_pos + 1 < _source.Length && _source[_pos + 1] == '/')
                            {
                                SkipToEndOfLine();
                                continue;
                            }
                            if (_pos + 1 < _source.Length && _source[_pos + 1] == '*')
                            {
                                SkipBlockComment();
                                continue;
                            }
                            _pos++;
                            continue;
                        case '\'':
                            ReadCharLiteral();
                            continue;
                        case '"':
                            ReadStringStartingAtQuote();
                            continue;
                        case '@':
                            if (_pos + 1 < _source.Length && _source[_pos + 1] == '"')
                            {
                                ReadVerbatimString();
                                continue;
                            }
                            if (_pos + 2 < _source.Length && _source[_pos + 1] == '$' && _source[_pos + 2] == '"')
                            {
                                ReadInterpolatedVerbatimString();
                                continue;
                            }
                            _pos++;
                            continue;
                        case '$':
                            if (TryReadInterpolatedOrRawString()) continue;
                            _pos++;
                            continue;
                        case ':':
                            if (_pos + 1 < _source.Length && _source[_pos + 1] == ':')
                            {
                                _pos += 2;
                                continue;
                            }
                            _pos++;
                            continue;
                        case '{': braceDepth++; _pos++; continue;
                        case '}': if (braceDepth > 0) braceDepth--; _pos++; continue;
                        case '(': parenDepth++; _pos++; continue;
                        case ')': if (parenDepth > 0) parenDepth--; _pos++; continue;
                        case '[': bracketDepth++; _pos++; continue;
                        case ']': if (bracketDepth > 0) bracketDepth--; _pos++; continue;
                        default: _pos++; continue;
                    }
                }
            }
            finally
            {
                _interpolationDepth--;
            }
        }

        private void SkipFormatSpecifier(int dollarCount, bool verbatim, bool raw)
        {
            while (_pos < _source.Length)
            {
                var c = _source[_pos];
                if (raw)
                {
                    if (c == '}')
                    {
                        var run = CountConsecutive('}');
                        if (run >= dollarCount)
                        {
                            _pos += dollarCount;
                            return;
                        }
                        _pos += run;
                        continue;
                    }
                    _pos++;
                    continue;
                }

                if (verbatim)
                {
                    if (c == '"' && _pos + 1 < _source.Length && _source[_pos + 1] == '"')
                    {
                        _pos += 2;
                        continue;
                    }
                    if (c == '}')
                    {
                        _pos++;
                        return;
                    }
                    _pos++;
                    continue;
                }

                if (c == '\\')
                {
                    _pos += Math.Min(2, _source.Length - _pos);
                    continue;
                }
                if (c == '}')
                {
                    _pos++;
                    return;
                }
                if (IsLineBreak(c)) return;
                _pos++;
            }
        }

        private int CountConsecutive(char target) => CountConsecutiveAt(_pos, target);

        private int CountConsecutiveAt(int start, char target)
        {
            var i = start;
            while (i < _source.Length && _source[i] == target) i++;
            return i - start;
        }
    }

    private ref struct Parser(string source, List<Span> members)
    {
        private readonly ReadOnlySpan<char> _source = source.AsSpan();
        private readonly List<Span> _members = members;
        private readonly Stack<Scope> _scopes = CreateInitialScopes();
        private readonly Stack<IfFrame> _ifStack = new();
        private Lexer _lexer = new(source.AsSpan());
        private Token _peek = default;
        private bool _hasPeek = false;
        private DeclState _decl = DeclState.Empty;

        private static Stack<Scope> CreateInitialScopes()
        {
            var scopes = new Stack<Scope>();
            scopes.Push(new Scope(ScopeKind.TopLevel, IsNamedExtension: false));
            return scopes;
        }

        public void Parse()
        {
            while (true)
            {
                var token = Advance();
                if (token.Kind == TokenKind.EndOfFile) break;

                switch (token.Kind)
                {
                    case TokenKind.DocComment:
                        if (_decl.DeclStart == -1 && _decl.DocStart == -1)
                            _decl.DocStart = token.Start;
                        break;

                    case TokenKind.Directive:
                        HandleDirective(token);
                        break;

                    case TokenKind.OpenBracket:
                        if (!_decl.HasHeaderToken)
                        {
                            if (_decl.DeclStart == -1) _decl.DeclStart = token.Start;
                            SkipBalanced(TokenKind.OpenBracket, TokenKind.CloseBracket);
                        }
                        else
                        {
                            _decl.AllTypeModifiers = false;
                            _decl.LastHeaderWasCloseParen = false;
                            SkipBalanced(TokenKind.OpenBracket, TokenKind.CloseBracket);
                        }
                        break;

                    case TokenKind.OpenParen:
                        if (_decl.DeclStart == -1) _decl.DeclStart = token.Start;
                        _decl.HasHeaderToken = true;
                        _decl.AllTypeModifiers = false;
                        _decl.HasParen = true;
                        SkipBalanced(TokenKind.OpenParen, TokenKind.CloseParen);
                        _decl.LastHeaderWasCloseParen = true;
                        break;

                    case TokenKind.Identifier:
                        HandleIdentifier(token);
                        break;

                    case TokenKind.VerbatimIdentifier:
                        if (_decl.DeclStart == -1) _decl.DeclStart = token.Start;
                        if (_decl.Kind == DeclKind.Type && !_decl.HasTypeName)
                        {
                            _decl.HasTypeName = true;
                            _decl.IsNamedExtension = _source.Slice(token.Start + 1, token.End - token.Start - 1).SequenceEqual("extension");
                        }
                        _decl.HasHeaderToken = true;
                        _decl.AllTypeModifiers = false;
                        _decl.LastHeaderWasCloseParen = false;
                        break;

                    case TokenKind.Star:
                    case TokenKind.Other:
                        if (_decl.DeclStart == -1) _decl.DeclStart = token.Start;
                        _decl.HasHeaderToken = true;
                        _decl.AllTypeModifiers = false;
                        _decl.LastHeaderWasCloseParen = false;
                        break;

                    case TokenKind.Arrow:
                        HandleArrow();
                        break;

                    case TokenKind.Equals:
                        HandleEquals();
                        break;

                    case TokenKind.Semicolon:
                        HandleSemicolon(token);
                        break;

                    case TokenKind.OpenBrace:
                        HandleOpenBrace();
                        break;

                    case TokenKind.CloseBrace:
                        if (_scopes.Count > 1) _scopes.Pop();
                        _decl = DeclState.Empty;
                        break;
                }
            }
        }

        private void HandleIdentifier(Token token)
        {
            var text = _source.Slice(token.Start, token.End - token.Start);
            if (_decl.DeclStart == -1) _decl.DeclStart = token.Start;

            var scope = _scopes.Peek();
            if (_decl.Kind == DeclKind.Unknown)
            {
                if (!_decl.HasHeaderToken && text.SequenceEqual("namespace"))
                {
                    _decl.Kind = DeclKind.Namespace;
                }
                else if (!_decl.HasHeaderToken && scope.Kind == ScopeKind.TypeBody &&
                    text.SequenceEqual("extension") && !scope.IsNamedExtension &&
                    IsExtensionBlockLookahead())
                {
                    _decl.Kind = DeclKind.ExtensionBlock;
                }
                else if (_decl.AllTypeModifiers)
                {
                    if (text.SequenceEqual("class") || text.SequenceEqual("struct") || text.SequenceEqual("interface"))
                    {
                        _decl.Kind = DeclKind.Type;
                    }
                    else if (text.SequenceEqual("enum"))
                    {
                        _decl.Kind = DeclKind.Enum;
                    }
                    else if (text.SequenceEqual("record"))
                    {
                        var next = Peek();
                        if (next.Kind is TokenKind.Identifier or TokenKind.VerbatimIdentifier)
                            _decl.Kind = DeclKind.Type;
                        else
                            _decl.AllTypeModifiers = false;
                    }
                    else if (text.SequenceEqual("delegate"))
                    {
                        if (Peek().Kind != TokenKind.Star)
                            _decl.Kind = DeclKind.Delegate;
                        else
                            _decl.AllTypeModifiers = false;
                    }
                    else if (!IsTypeModifier(text))
                    {
                        _decl.AllTypeModifiers = false;
                    }
                }
            }

            if (_decl.Kind == DeclKind.Type && !_decl.HasTypeName &&
                !text.SequenceEqual("class") && !text.SequenceEqual("struct") &&
                !text.SequenceEqual("interface") && !text.SequenceEqual("record"))
            {
                _decl.HasTypeName = true;
                _decl.IsNamedExtension = text.SequenceEqual("extension");
            }

            if (scope.Kind == ScopeKind.TypeBody && _decl.Kind == DeclKind.Unknown && text.SequenceEqual("event"))
                _decl.HasEventKeyword = true;

            if (_decl.LastHeaderWasCloseParen && text.SequenceEqual("where"))
                _decl.SawWhereAfterParen = true;

            _decl.HasHeaderToken = true;
            _decl.LastHeaderWasCloseParen = false;
        }

        private bool IsExtensionBlockLookahead()
        {
            var next = Peek();
            if (next.Kind == TokenKind.OpenParen) return true;
            return next.Kind == TokenKind.Other && next.End - next.Start == 1 && _source[next.Start] == '<';
        }

        private void HandleArrow()
        {
            var isMember = _scopes.Peek().Kind == ScopeKind.TypeBody &&
                _decl.Kind == DeclKind.Unknown && _decl.HasHeaderToken;
            var start = _decl.EffectiveStart;
            var end = SkipExpressionUntilSemicolon();
            if (isMember && start >= 0 && end > start)
                _members.Add(new Span(start, end));
            _decl = DeclState.Empty;
        }

        private void HandleEquals()
        {
            var isEvent = _scopes.Peek().Kind == ScopeKind.TypeBody &&
                _decl.Kind == DeclKind.Unknown && _decl.HasEventKeyword;
            var start = _decl.EffectiveStart;
            var end = SkipExpressionUntilSemicolon();
            if (isEvent && start >= 0 && end > start)
                _members.Add(new Span(start, end));
            _decl = DeclState.Empty;
        }

        private void HandleSemicolon(Token token)
        {
            if (_scopes.Peek().Kind == ScopeKind.TypeBody && _decl.Kind == DeclKind.Unknown && _decl.HasHeaderToken)
            {
                var isMember = _decl.HasEventKeyword ||
                    (_decl.HasParen && (_decl.LastHeaderWasCloseParen || _decl.SawWhereAfterParen));
                var start = _decl.EffectiveStart;
                if (isMember && start >= 0)
                    _members.Add(new Span(start, token.End));
            }
            _decl = DeclState.Empty;
        }

        private void HandleOpenBrace()
        {
            switch (_decl.Kind)
            {
                case DeclKind.Namespace:
                    _scopes.Push(new Scope(ScopeKind.Namespace, IsNamedExtension: false));
                    _decl = DeclState.Empty;
                    return;

                case DeclKind.Type:
                    _scopes.Push(new Scope(ScopeKind.TypeBody, _decl.IsNamedExtension));
                    _decl = DeclState.Empty;
                    return;

                case DeclKind.ExtensionBlock:
                    _scopes.Push(new Scope(ScopeKind.TypeBody, IsNamedExtension: false));
                    _decl = DeclState.Empty;
                    return;

                case DeclKind.Enum:
                    SkipBodyBraces();
                    _decl = DeclState.Empty;
                    return;
            }

            var isMember = _scopes.Peek().Kind == ScopeKind.TypeBody && _decl.HasHeaderToken &&
                _decl.Kind != DeclKind.Delegate;
            var start = _decl.EffectiveStart;
            var end = SkipBodyBraces();
            if (isMember && Peek().Kind == TokenKind.Equals)
            {
                Advance();
                var initEnd = SkipExpressionUntilSemicolon();
                if (initEnd > end) end = initEnd;
            }

            if (isMember && start >= 0 && end > start)
                _members.Add(new Span(start, end));

            _decl = DeclState.Empty;
        }

        private void HandleDirective(Token token)
        {
            while (true)
            {
                var name = DirectiveName(_source.Slice(token.Start, token.End - token.Start), out var remainder);
                if (name.SequenceEqual("if"))
                {
                    if (IsFalseCondition(remainder))
                    {
                        while (true)
                        {
                            token = SkipToNextBranchDirective();
                            if (token.Kind != TokenKind.Directive) return;

                            var nextName = DirectiveName(_source.Slice(token.Start, token.End - token.Start), out var nextRem);
                            if (nextName.SequenceEqual("endif")) return;
                            if (nextName.SequenceEqual("elif") && IsFalseCondition(nextRem)) continue;

                            _ifStack.Push(new IfFrame(_scopes.Count, _members.Count, _decl, null, HasFirstBranchEnd: false, OpenDeclStart: -1));
                            return;
                        }
                    }

                    _ifStack.Push(new IfFrame(_scopes.Count, _members.Count, _decl, null, HasFirstBranchEnd: false, OpenDeclStart: -1));
                    return;
                }

                if (name.SequenceEqual("elif") || name.SequenceEqual("else"))
                {
                    if (_ifStack.Count == 0) return;

                    var frame = _ifStack.Pop();
                    if (!frame.HasFirstBranchEnd)
                    {
                        var openStart = frame.EntryDecl.DeclStart == -1 && _decl.DeclStart != -1
                            ? _decl.EffectiveStart
                            : -1;
                        var firstScopes = _scopes.Count != frame.ScopeCount ? SnapshotScopes() : null;
                        frame = frame with
                        {
                            FirstBranchScopes = firstScopes,
                            HasFirstBranchEnd = true,
                            OpenDeclStart = openStart
                        };
                    }

                    RestoreScopeCount(frame.ScopeCount);
                    if (_members.Count > frame.EntryMemberCount)
                    {
                        _decl = DeclState.Empty;
                    }
                    else
                    {
                        _decl = frame.EntryDecl;
                        if (frame.OpenDeclStart != -1 && _decl.DeclStart == -1 && _decl.DocStart == -1)
                            _decl.DocStart = frame.OpenDeclStart;
                    }

                    _ifStack.Push(frame);

                    if (name.SequenceEqual("elif") && IsFalseCondition(remainder))
                    {
                        token = SkipToNextBranchDirective();
                        if (token.Kind != TokenKind.Directive) return;
                        continue;
                    }
                    return;
                }

                if (name.SequenceEqual("endif"))
                {
                    if (_ifStack.Count == 0) return;

                    var frame = _ifStack.Pop();
                    if (frame.FirstBranchScopes != null && _scopes.Count == frame.ScopeCount)
                        RestoreScopes(frame.FirstBranchScopes);
                    return;
                }

                return;
            }
        }

        private Token SkipToNextBranchDirective()
        {
            var nesting = 0;
            while (true)
            {
                var token = Advance();
                if (token.Kind == TokenKind.EndOfFile) return token;
                if (token.Kind != TokenKind.Directive) continue;

                var name = DirectiveName(_source.Slice(token.Start, token.End - token.Start), out _);
                if (name.SequenceEqual("if"))
                {
                    nesting++;
                }
                else if (name.SequenceEqual("endif"))
                {
                    if (nesting == 0) return token;
                    nesting--;
                }
                else if (nesting == 0 && (name.SequenceEqual("elif") || name.SequenceEqual("else")))
                {
                    return token;
                }
            }
        }

        private Scope[] SnapshotScopes()
        {
            var arr = _scopes.ToArray();
            Array.Reverse(arr);
            return arr;
        }

        private void RestoreScopeCount(int targetCount)
        {
            while (_scopes.Count > targetCount && _scopes.Count > 1)
                _scopes.Pop();
        }

        private void RestoreScopes(Scope[] snapshot)
        {
            _scopes.Clear();
            foreach (var scope in snapshot)
                _scopes.Push(scope);
        }

        private void SkipBalanced(TokenKind open, TokenKind close)
        {
            var depth = 1;
            Stack<BodyIfFrame>? ifStack = null;

            while (true)
            {
                var token = Advance();
                if (token.Kind == TokenKind.EndOfFile) return;

                if (token.Kind == open)
                {
                    depth++;
                }
                else if (token.Kind == close)
                {
                    if (depth > 0 && --depth == 0)
                    {
                        if (ifStack == null || ifStack.Count == 0) return;
                        if (Peek().Kind != TokenKind.Directive) return;
                    }
                }
                else if (token.Kind == TokenKind.Directive)
                {
                    HandleBodyDirective(token, ref depth, ref ifStack, allowOuterIfTransfer: true);
                    if (depth == 0 && (ifStack == null || ifStack.Count == 0)) return;
                }
            }
        }

        private int SkipBodyBraces()
        {
            var depth = 1;
            var lastCloseEnd = -1;
            Stack<BodyIfFrame>? ifStack = null;

            while (true)
            {
                var token = Advance();
                if (token.Kind == TokenKind.EndOfFile) return lastCloseEnd;

                if (token.Kind == TokenKind.OpenBrace)
                {
                    depth++;
                }
                else if (token.Kind == TokenKind.CloseBrace)
                {
                    if (depth > 0 && --depth == 0)
                    {
                        lastCloseEnd = token.End;
                        if (ifStack == null || ifStack.Count == 0)
                            return lastCloseEnd;

                        if (Peek().Kind != TokenKind.Directive)
                            return lastCloseEnd;
                    }
                }
                else if (token.Kind == TokenKind.Directive)
                {
                    HandleBodyDirective(token, ref depth, ref ifStack, allowOuterIfTransfer: true);
                    if (depth == 0 && (ifStack == null || ifStack.Count == 0))
                        return lastCloseEnd;
                }
            }
        }

        private int SkipExpressionUntilSemicolon()
        {
            var braceDepth = 0;
            var parenDepth = 0;
            var bracketDepth = 0;
            var lastSemiEnd = -1;
            Stack<BodyIfFrame>? ifStack = null;

            while (true)
            {
                if (braceDepth == 0 && parenDepth == 0 && bracketDepth == 0 && Peek().Kind == TokenKind.CloseBrace)
                    return lastSemiEnd;

                var token = Advance();
                if (token.Kind == TokenKind.EndOfFile) return lastSemiEnd;

                switch (token.Kind)
                {
                    case TokenKind.Semicolon when braceDepth == 0 && parenDepth == 0 && bracketDepth == 0:
                        lastSemiEnd = token.End;
                        if (ifStack == null || ifStack.Count == 0)
                            return lastSemiEnd;
                        if (Peek().Kind != TokenKind.Directive)
                            return lastSemiEnd;
                        break;
                    case TokenKind.OpenBrace: braceDepth++; break;
                    case TokenKind.CloseBrace: if (braceDepth > 0) braceDepth--; break;
                    case TokenKind.OpenParen: parenDepth++; break;
                    case TokenKind.CloseParen: if (parenDepth > 0) parenDepth--; break;
                    case TokenKind.OpenBracket: bracketDepth++; break;
                    case TokenKind.CloseBracket: if (bracketDepth > 0) bracketDepth--; break;
                    case TokenKind.Directive:
                        HandleBodyDirective(token, ref braceDepth, ref ifStack, allowOuterIfTransfer: lastSemiEnd == -1);
                        if (lastSemiEnd != -1 && braceDepth == 0 && parenDepth == 0 && bracketDepth == 0 &&
                            (ifStack == null || ifStack.Count == 0))
                        {
                            return lastSemiEnd;
                        }
                        break;
                }
            }
        }

        private void HandleBodyDirective(Token token, ref int depth, ref Stack<BodyIfFrame>? ifStack, bool allowOuterIfTransfer)
        {
            while (true)
            {
                var name = DirectiveName(_source.Slice(token.Start, token.End - token.Start), out var remainder);
                if (name.SequenceEqual("if"))
                {
                    if (IsFalseCondition(remainder))
                    {
                        while (true)
                        {
                            token = SkipToNextBranchDirective();
                            if (token.Kind != TokenKind.Directive) return;

                            var nextName = DirectiveName(_source.Slice(token.Start, token.End - token.Start), out var nextRem);
                            if (nextName.SequenceEqual("endif")) return;
                            if (nextName.SequenceEqual("elif") && IsFalseCondition(nextRem)) continue;

                            ifStack ??= new Stack<BodyIfFrame>();
                            ifStack.Push(new BodyIfFrame(depth, -1, HasFirstBranchEnd: false));
                            return;
                        }
                    }

                    ifStack ??= new Stack<BodyIfFrame>();
                    ifStack.Push(new BodyIfFrame(depth, -1, HasFirstBranchEnd: false));
                    return;
                }

                if (name.SequenceEqual("elif") || name.SequenceEqual("else"))
                {
                    if (ifStack == null || ifStack.Count == 0)
                    {
                        if (!allowOuterIfTransfer || _ifStack.Count == 0) return;

                        _ifStack.Pop();
                        ifStack ??= new Stack<BodyIfFrame>();
                        ifStack.Push(new BodyIfFrame(EntryDepth: 0, FirstBranchEndDepth: depth, HasFirstBranchEnd: true));
                        depth = 0;

                        if (name.SequenceEqual("elif") && IsFalseCondition(remainder))
                        {
                            token = SkipToNextBranchDirective();
                            if (token.Kind != TokenKind.Directive) return;
                            continue;
                        }
                        return;
                    }

                    var frame = ifStack.Pop();
                    if (!frame.HasFirstBranchEnd)
                        frame = frame with { FirstBranchEndDepth = depth, HasFirstBranchEnd = true };
                    depth = frame.EntryDepth;
                    ifStack.Push(frame);

                    if (name.SequenceEqual("elif") && IsFalseCondition(remainder))
                    {
                        token = SkipToNextBranchDirective();
                        if (token.Kind != TokenKind.Directive) return;
                        continue;
                    }
                    return;
                }

                if (name.SequenceEqual("endif"))
                {
                    if (ifStack == null || ifStack.Count == 0)
                    {
                        if (allowOuterIfTransfer && _ifStack.Count > 0)
                            _ifStack.Pop();
                        return;
                    }

                    var frame = ifStack.Pop();
                    if (frame.HasFirstBranchEnd)
                        depth = frame.FirstBranchEndDepth;
                    return;
                }

                return;
            }
        }

        private Token Advance()
        {
            if (_hasPeek)
            {
                _hasPeek = false;
                return _peek;
            }
            return _lexer.NextToken();
        }

        private Token Peek()
        {
            if (!_hasPeek)
            {
                _peek = _lexer.NextToken();
                _hasPeek = true;
            }
            return _peek;
        }
    }
}
