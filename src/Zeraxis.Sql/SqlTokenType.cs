namespace Zeraxis.Sql;

/// <summary>
/// Tokens for the Zeraxis SQL dialect (Phase 4 subset).
/// </summary>
public enum SqlTokenType
{
    EOF,
    Identifier,
    IntegerLiteral,
    DecimalLiteral,
    StringLiteral,
    KeywordSelect,
    KeywordFrom,
    KeywordWhere,
    KeywordCreate,
    KeywordTable,
    KeywordAt,
    KeywordSnapshot,
    KeywordRevision,
    KeywordHistory,
    KeywordResolve,
    KeywordBatch,
    KeywordPromote,
    KeywordTo,
    KeywordGold,
    KeywordSystemGtri,
    KeywordAs,
    KeywordKnown,
    KeywordValueAt,
    KeywordContributionAt,
    Equals,
    GreaterThan,
    LessThan,
    Comma,
    LeftParen,
    RightParen,
    Dot,
    Semicolon,
    Invalid,
    Parameter,
    Symbol,
    QuotedIdentifier
}

