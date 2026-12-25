// SPDX-FileCopyrightText: 2025-2026 Cesium contributors <https://github.com/ForNeVeR/Cesium>
//
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Cesium.Core;
using Cesium.Core.Warnings;
using Yoakke.SynKit.Lexer;
using Yoakke.SynKit.Parser;
using Yoakke.SynKit.Text;
using Range = Yoakke.SynKit.Text.Range;

namespace Cesium.Preprocessor;

public class MacroExpansionEngine(IWarningProcessor<PreprocessorWarning> warningProcessor, IMacroContext macroContext)
{
    public IEnumerable<IToken<CPreprocessorTokenType>> ExpandMacros(IEnumerable<IToken<CPreprocessorTokenType>> tokens) =>
        ExpandMacros(tokens, ImmutableHashSet<string>.Empty);

    /// <param name="tokens">Tokens to expand.</param>
    /// <param name="disabledMacros">
    /// Names of the macros currently being replaced. Per the C23 Standard, section 6.10.4.4 Rescanning and further
    /// replacement, these are not replaced again.
    /// </param>
    private IEnumerable<IToken<CPreprocessorTokenType>> ExpandMacros(
        IEnumerable<IToken<CPreprocessorTokenType>> tokens,
        ImmutableHashSet<string> disabledMacros)
    {
        using var lexer = new TransactionalLexer(tokens, warningProcessor);
        while (!lexer.IsEnd)
        {
            var token = lexer.Consume();
            if (token is { Kind: CPreprocessorTokenType.PreprocessingToken } and not NonReplaceableToken)
            {
                var macroName = token.Text;
                if (!macroContext.TryResolveMacro(macroName, out var parameters, out var replacement))
                {
                    yield return token;
                    continue;
                }

                if (disabledMacros.Contains(macroName))
                {
                    // The macro refers to itself (directly or not): leave its name as is, and never replace it later.
                    yield return new NonReplaceableToken(token);
                    continue;
                }

                var maybeArguments = ParseArguments(token, parameters, lexer, disabledMacros);
                if (maybeArguments is not {} arguments)
                {
                    // Not a macro call, just emit the token.
                    yield return token;
                    continue;
                }

                if (arguments.IsError)
                    CPreprocessor.RaisePreprocessorParseError(arguments.Error);

                var nestedDisabledMacros = disabledMacros.Add(macroName);
                var substituted = SubstituteMacroArguments(token, arguments.Ok, replacement, nestedDisabledMacros);
                foreach (var replaced in ExpandMacros(ExpandMacros(substituted, nestedDisabledMacros), nestedDisabledMacros))
                {
                    yield return replaced;
                }
            }
            else
            {
                yield return token;
            }
        }
    }

    /// <returns><c>null</c> ⇒ do not expand, non-<c>null</c> ⇒ expand if ok, throw error if not ok.</returns>
    private ParseResult<MacroArguments>? ParseArguments(
        IToken<CPreprocessorTokenType> macroNameToken,
        MacroParameters? parameters,
        TransactionalLexer lexer,
        ImmutableHashSet<string> disabledMacros)
    {
        using var transaction = lexer.BeginTransaction();

        if (parameters == null)
        {
            MacroArguments emptyResult = new(new(), new());
            return transaction.End<MacroArguments>(ParseResult.Ok(emptyResult, 0));
        }

        if (lexer.IsEnd)
        {
            // A macro has some parameters, but we are at the end of the token stream, so no arguments is available. We
            // should just skip expanding this macro.
            var location = lexer.LastToken?.Location
                           ?? new SourceLocationInfo("<unknown>", null, null);
            transaction.End(ParseResult.Error(",", null, location, "macro arguments"));
            return null;
        }

        if (Consume() is var leftBrace and not { Kind: CPreprocessorTokenType. LeftParen })
        {
            SourceLocationInfo location = leftBrace.Location;
            transaction.End(ParseResult.Error(",", leftBrace, location, "macro arguments"));
            return null; // no braces at all means we should just skip expanding this macro
        }

        var namedArguments = new Dictionary<string, List<IToken<CPreprocessorTokenType>>>();
        var isFirstArgument = true;
        bool? hasEmptySubstitution = null;
        foreach (var parameterToken in parameters.Parameters)
        {
            if (isFirstArgument)
            {
                isFirstArgument = false;
            }
            else if (Consume() is var comma and not { Text: "," or ")" })
            {
                SourceLocationInfo location = comma.Location;
                return transaction.End(ParseResult.Error(",", comma, location, "macro arguments"));
            }

            var name = parameterToken.Text;
            var argument = ParseArgument(lexer, disabledMacros);
            if (argument.IsError)
                return transaction.End(argument.Error);

            if (argument.Ok.Value.Count == 0 && hasEmptySubstitution == null)
            {
                hasEmptySubstitution = true;
                warningProcessor.EmitWarning(
                    new PreprocessorWarning(
                        macroNameToken.Location,
                        $"Not enough parameters passed to function-like macro invocation {macroNameToken.Text}."));
            }

            namedArguments[name] = argument.Ok;
        }

        var varArgs = new List<List<IToken<CPreprocessorTokenType>>>();
        if (parameters.HasEllipsis)
        {
            while (Peek() is not { Kind: CPreprocessorTokenType.RightParen })
            {
                if (isFirstArgument)
                {
                    isFirstArgument = false;
                }
                else if (Consume() is var comma and not { Text: "," })
                {
                    SourceLocationInfo location = comma.Location;
                    return transaction.End(ParseResult.Error(",", comma, location, "macro arguments"));
                }

                var varArg = ParseArgument(lexer, disabledMacros);
                if (varArg.IsError)
                    return transaction.End(varArg.Error);

                varArgs.Add(varArg.Ok);
            }
        }

        if (Consume() is var token and not { Kind: CPreprocessorTokenType.RightParen })
        {
            SourceLocationInfo location = token.Location;
            return transaction.End(ParseResult.Error(")", token, location, "macro arguments"));
        }

        var result = new MacroArguments(namedArguments, varArgs);
        return transaction.End<MacroArguments>(ParseResult.Ok(result, 0));

        IToken<CPreprocessorTokenType> Consume()
        {
            IToken<CPreprocessorTokenType> currentToken;
            do
            {
                currentToken = lexer.Consume();
            } while (!lexer.IsEnd && currentToken is { Kind: CPreprocessorTokenType.WhiteSpace or CPreprocessorTokenType.Comment });

            return currentToken;
        }

        IToken<CPreprocessorTokenType> Peek()
        {
            IToken<CPreprocessorTokenType> currentToken;
            var index = 0;
            do
            {
                currentToken = lexer.Peek(index++);
            } while (currentToken is { Kind: CPreprocessorTokenType.WhiteSpace or CPreprocessorTokenType.Comment });

            return currentToken;
        }
    }

    private static readonly IReadOnlyDictionary<string, Func<IToken, string>> _simpleSubstitutors = new Dictionary<string, Func<IToken, string>> {
        ["__FILE__"] = token =>  "\"" + token
            .Location
            .File?
            .Path
            .Replace("\\", "\\\\") + "\"",
        ["__LINE__"] = token =>
        {
            var line = token.Location.Range.Start.Line + 1;
            return line.ToString(CultureInfo.InvariantCulture);
        },
        ["__CESIUM__"] = _ => "1"
    };

    /// <remarks>
    /// <para>ISO C Standard, section 6.10.4.1 Argument substitution.</para>
    /// <para>Additionally, contains some extensions described in <c>docs/language-extensions.md</c>.</para>
    /// </remarks>
    private IEnumerable<IToken<CPreprocessorTokenType>> SubstituteMacroArguments(
        IToken macroNameToken,
        MacroArguments arguments,
        IList<IToken<CPreprocessorTokenType>> replacement,
        ImmutableHashSet<string> disabledMacros)
    {
        if (_simpleSubstitutors.TryGetValue(macroNameToken.Text, out var substitutor))
        {
            yield return new Token<CPreprocessorTokenType>(
                macroNameToken.Range,
                macroNameToken.Location,
                substitutor(macroNameToken),
                CPreprocessorTokenType.PreprocessingToken);
            yield break;
        }

        using var lexer = new TransactionalLexer(replacement, warningProcessor);
        var spaceBuffer = new List<IToken<CPreprocessorTokenType>>();
        IEnumerable<IToken<CPreprocessorTokenType>> ClearSpaceBuffer()
        {
            foreach (var space in spaceBuffer)
            {
                yield return space;
            }

            spaceBuffer.Clear();
        }

        while (!lexer.IsEnd)
        {
            var token = lexer.Consume();
            switch (token)
            {
                case { Kind: CPreprocessorTokenType.WhiteSpace }:
                    spaceBuffer.Add(token);
                    break;
                case { Text: "#" } when PeekSignificant() is { Kind: CPreprocessorTokenType.PreprocessingToken }:
                {
                    var next = ConsumeSignificant();
                    var sequence = SubstituteToken(next);

                    foreach (var space in ClearSpaceBuffer())
                    {
                        yield return space;
                    }

                    yield return new Token<CPreprocessorTokenType>(
                        next.Range,
                        next.Location,
                        Stringify(sequence),
                        CPreprocessorTokenType.PreprocessingToken);
                    break;
                }
                case { Text: "##" }:
                {
                    // Drop buffered spaces.
                    spaceBuffer.Clear();

                    if (PeekSignificant() is null)
                    {
                        throw new PreprocessorException(
                            token.Location,
                            "## cannot appear at the end of a macro replacement list.");
                    }

                    var next = ConsumeSignificant();
                    if (next is { Text: "__VA_OPT__" })
                    {
                        // May give any number of tokens, including none.
                        token = next;
                        goto default;
                    }

                    var sequence = ExpandMacros(ProcessTokenNoHash(next), disabledMacros);

                    // TODO[#542]: Figure out what to do if the sequence is more than one item.
                    yield return new Token<CPreprocessorTokenType>(
                        next.Range,
                        next.Location,
                        sequence.Single().Text,
                        CPreprocessorTokenType.PreprocessingToken);
                    break;
                }
                default:
                {
                    foreach (var space in ClearSpaceBuffer())
                    {
                        yield return space;
                    }

                    var sequence = SubstituteToken(token);
                    foreach (var item in sequence)
                    {
                        yield return item;
                    }
                    break;
                }
            }
        }

        foreach (var space in spaceBuffer)
        {
            yield return space;
        }
        yield break;

        IToken<CPreprocessorTokenType>? PeekSignificant()
        {
            for (var i = 0; !lexer.IsEnd; ++i)
            {
                var currentToken = lexer.Peek(i);
                if (currentToken is not
                    {
                        Kind: CPreprocessorTokenType.WhiteSpace
                            or CPreprocessorTokenType.Comment
                            or CPreprocessorTokenType.NewLine
                    })
                    return currentToken;
            }

            return null;
        }

        IToken<CPreprocessorTokenType> ConsumeSignificant()
        {
            IToken<CPreprocessorTokenType> currentToken;
            do
            {
                currentToken = lexer.Consume();
            } while (currentToken is
                     {
                         Kind: CPreprocessorTokenType.WhiteSpace
                            or CPreprocessorTokenType.Comment
                            or CPreprocessorTokenType.NewLine
                     });

            return currentToken;
        }

        IEnumerable<IToken<CPreprocessorTokenType>> SubstituteToken(IToken<CPreprocessorTokenType> token) =>
            token is { Text: "__VA_OPT__" }
                ? SubstituteVaOpt(token)
                : ExpandMacros(ProcessTokenNoHash(token), disabledMacros);

        // C23 Standard, section 6.10.5.1 Argument substitution.
        IEnumerable<IToken<CPreprocessorTokenType>> SubstituteVaOpt(IToken<CPreprocessorTokenType> vaOpt)
        {
            while (!lexer.IsEnd && lexer.Peek() is { Kind: CPreprocessorTokenType.WhiteSpace })
                lexer.Consume();

            if (lexer.IsEnd || lexer.Consume() is not { Kind: CPreprocessorTokenType.LeftParen })
                throw new PreprocessorException(vaOpt.Location, "__VA_OPT__ must be followed by '('.");

            var content = new List<IToken<CPreprocessorTokenType>>();
            var depth = 1;
            while (true)
            {
                if (lexer.IsEnd)
                    throw new PreprocessorException(vaOpt.Location, "Unterminated __VA_OPT__.");

                var token = lexer.Consume();
                if (token is { Text: "__VA_OPT__" })
                    throw new PreprocessorException(token.Location, "__VA_OPT__ cannot be nested.");

                if (token is { Kind: CPreprocessorTokenType.LeftParen }) ++depth;
                if (token is { Kind: CPreprocessorTokenType.RightParen } && --depth == 0) break;
                if (content.Count > 0 || token is not { Kind: CPreprocessorTokenType.WhiteSpace }) content.Add(token);
            }

            while (content is [.., { Kind: CPreprocessorTokenType.WhiteSpace }])
                content.RemoveAt(content.Count - 1);

            // Separate the content from a PreprocessingToken directly after it, unless that is an empty argument.
            if (!lexer.IsEnd
                && lexer.Peek() is { Kind: CPreprocessorTokenType.PreprocessingToken } next
                && ProcessTokenNoHash(next).Any())
                spaceBuffer.Add(new Token<CPreprocessorTokenType>(
                    next.Range, next.Location, " ", CPreprocessorTokenType.WhiteSpace));

            // Do not rescan the content alone: a macro call may end after it, as in EXAMPLE 1 of the section.
            return arguments.VarArg is [] or [[]]
                ? []
                : SubstituteMacroArguments(macroNameToken, arguments, content, disabledMacros);
        }

        IEnumerable<IToken<CPreprocessorTokenType>> ProcessTokenNoHash(IToken<CPreprocessorTokenType> token)
        {
            switch (token)
            {
                case { Kind: CPreprocessorTokenType.PreprocessingToken, Text: var text }
                    when arguments.Named.TryGetValue(text, out var argument):
                {
                    // macro argument substitution
                    foreach (var argumentToken in argument)
                    {
                        yield return argumentToken;
                    }

                    break;
                }
                case { Kind: CPreprocessorTokenType.PreprocessingToken, Text: "__VA_ARGS__" }:
                {
                    var isFirst = true;
                    foreach (var varArg in arguments.VarArg)
                    {
                        // Comma before each but the first.
                        if (isFirst) isFirst = false;
                        else
                        {
                            yield return new Token<CPreprocessorTokenType>(
                                new Range(),
                                new Location(),
                                ",",
                                CPreprocessorTokenType.Separator);
                        }

                        foreach (var argToken in varArg)
                            yield return argToken;
                    }

                    break;
                }
                default:
                    yield return token;
                    break;
            }
        }

        string Stringify(IEnumerable<IToken<CPreprocessorTokenType>> tokens)
        {
            // According to the standard, and whitespace sequence gets replaced with a single space.
            var replaced = ReplaceWhitespace();
            var builder = new StringBuilder("\"");
            foreach (var token in replaced)
            {
                foreach (var c in token.Text)
                {
                    builder.Append(c switch
                    {
                        '\\' or '\"' => "\\" + c,
                        _ => c.ToString()
                    });
                }
            }
            builder.Append('"');
            return builder.ToString();

            IEnumerable<IToken<CPreprocessorTokenType>> ReplaceWhitespace()
            {
                var spaceEater = false;
                foreach (var token in tokens)
                {
                    if (token is {
                            Kind: CPreprocessorTokenType.WhiteSpace
                                or CPreprocessorTokenType.Comment
                                or CPreprocessorTokenType.NewLine
                        })
                    {
                        if (spaceEater) continue;

                        spaceEater = true;
                        var spaceToken = token.Text == " " ? token : new Token<CPreprocessorTokenType>(
                            token.Range,
                            token.Location,
                            " ",
                            CPreprocessorTokenType.WhiteSpace);
                        yield return spaceToken;
                    }
                    else
                    {
                        spaceEater = false;
                        yield return token;
                    }
                }
            }
        }
    }

    private ParseResult<List<IToken<CPreprocessorTokenType>>> ParseArgument(
        TransactionalLexer lexer,
        ImmutableHashSet<string> disabledMacros)
    {
        using var transaction = lexer.BeginTransaction();

        if (lexer.IsEnd)
            return ParseResult.Error("argument", "end of stream", 0, "macro argument");

        SourceLocationInfo argumentStartLocation = lexer.Peek().Location;
        var argument = new List<IToken<CPreprocessorTokenType>>();
        while (!lexer.IsEnd && lexer.Peek() is not ({ Kind: CPreprocessorTokenType.RightParen } or { Text: "," }))
        {
            var token = lexer.Consume();
            argument.Add(token);
            if (token is { Kind: CPreprocessorTokenType.LeftParen })
            {
                var tail = ParseNestedParenthesesBlock(token.Location);
                if (!tail.IsOk)
                    return transaction.End(tail.Error);
            }
        }

        if (lexer.IsEnd)
            return transaction.End(ParseResult.Error(") or ,", null, argumentStartLocation, "macro argument"));

        var processedArgument = TrimStartingWhitespace(ExpandMacros(argument, disabledMacros)).ToList();
        return transaction.End<List<IToken<CPreprocessorTokenType>>>(ParseResult.Ok(processedArgument, 0));

        ParseResult<object?> ParseNestedParenthesesBlock(SourceLocationInfo start)
        {
            while (!lexer.IsEnd && lexer.Peek() is not { Kind: CPreprocessorTokenType.RightParen })
            {
                var token = lexer.Consume();
                argument.Add(token);
                if (token is { Kind: CPreprocessorTokenType.LeftParen })
                {
                    var tail = ParseNestedParenthesesBlock(token.Location);
                    if (!tail.IsOk)
                        return tail;
                }
            }

            if (lexer.IsEnd)
                return ParseResult.Error("terminated macro argument", null, start, "macro argument nested parentheses block");

            var rightParen = lexer.Consume();
            argument.Add(rightParen);
            return ParseResult.Ok<object?>(null, 0);
        }

        IEnumerable<IToken<CPreprocessorTokenType>> TrimStartingWhitespace(
            IEnumerable<IToken<CPreprocessorTokenType>> tokens) =>
            tokens.SkipWhile(t => t is
            {
                Kind: CPreprocessorTokenType.WhiteSpace
                    or CPreprocessorTokenType.Comment
                    or CPreprocessorTokenType.NewLine
            });
    }

    private record MacroArguments(
        Dictionary<string, List<IToken<CPreprocessorTokenType>>> Named,
        List<List<IToken<CPreprocessorTokenType>>> VarArg
    );
}
