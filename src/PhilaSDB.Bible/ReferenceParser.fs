module PhilaSDB.Bible.ReferenceParser

open System
open System.Text.RegularExpressions
open Domain

/// Normalize roman numeral book prefixes: "I " → "1 ", "II " → "2 ", "III " → "3 "
let private normalizeRomanPrefix (s: string) =
    let t = s.Trim()
    if t.StartsWith("III ", StringComparison.OrdinalIgnoreCase) then "3 " + t.Substring(4)
    elif t.StartsWith("II ", StringComparison.OrdinalIgnoreCase) then "2 " + t.Substring(3)
    elif t.StartsWith("I ", StringComparison.OrdinalIgnoreCase) then "1 " + t.Substring(2)
    else t

/// Try to find the book name by scanning from longest prefix to shortest.
/// Returns (BookInfo, remaining suffix string) option
let private tryFindBook (token: string) : (BookInfo * string) option =
    let normalized = normalizeRomanPrefix (token.Trim())
    let lower = normalized.ToLowerInvariant()

    // Try longest-first prefix matching against all known aliases
    let mutable found = None
    let mutable i = lower.Length
    while i > 0 && found.IsNone do
        let prefix = lower.Substring(0, i).TrimEnd()
        match bookByAlias |> Map.tryFind prefix with
        | Some book ->
            let suffix = normalized.Substring(prefix.Length).Trim()
            found <- Some (book, suffix)
        | None ->
            i <- i - 1
    found

/// Levenshtein-based fuzzy fallback for the book portion.
/// Returns (BookInfo, distance) option so callers can guard against boundary matches.
let private fuzzyFindBook (bookPart: string) : (BookInfo * int) option =
    let lower = bookPart.ToLowerInvariant().Trim()
    if lower.Length = 0 then None
    else
        // Scale threshold by word length to avoid false positives on short words
        let maxDist =
            if lower.Length <= 3 then 1
            elif lower.Length <= 5 then 2
            else 3
        let mutable best: (BookInfo * int) option = None
        for kvp in bookByAlias |> Map.toSeq do
            let alias, book = kvp
            let dist = Fastenshtein.Levenshtein.Distance(lower, alias)
            match best with
            | None when dist <= maxDist -> best <- Some (book, dist)
            | Some (_, bd) when dist < bd && dist <= maxDist -> best <- Some (book, dist)
            | _ -> ()
        best

// Regex: chapter[:verse][-chapter[:verse]]
// Groups: 1=ch1, 2=vs1 (opt), 3=ch2orVs2 (opt), 4=vs2 (opt when cross-chapter)
let private chapterVerseRe =
    Regex(@"^(\d+)(?::(\d+))?(?:\s*-\s*(\d+)(?::(\d+))?)?$", RegexOptions.Compiled)

// Regex for cross-book ranges: "ch:vs - BookName ch:vs"
// Groups: 1=ch, 2=vs, 3=rest (book name + suffix)
let private crossBookRangeRe =
    Regex(@"^(\d+):(\d+)\s*[-–]\s*(.+)$", RegexOptions.Compiled)

let private parseInt (s: string) =
    match Int32.TryParse(s) with
    | true, n -> Some n
    | _ -> None

/// Check if a string contains any letter characters
let private containsLetters (s: string) =
    s |> Seq.exists Char.IsLetter

/// Check if a string contains any digit characters
let private containsDigits (s: string) =
    s |> Seq.exists Char.IsDigit

/// Parse chapter:verse suffix after book name has been identified.
/// Returns PassageRef list (may be multiple for chapter ranges).
let private parseSuffix (book: BookInfo) (suffix: string) : PassageRef list =
    if String.IsNullOrWhiteSpace(suffix) then
        // No suffix → default to chapter 1
        [ WholeChapter (book.OsisId, 1) ]
    else
        let s = suffix.Trim()
        let m = chapterVerseRe.Match(s)
        if m.Success then
            let g = m.Groups
            let ch1 = g.[1].Value |> parseInt
            let vs1 = if g.[2].Success then g.[2].Value |> parseInt else None
            let g3  = if g.[3].Success then g.[3].Value |> parseInt else None
            let vs2 = if g.[4].Success then g.[4].Value |> parseInt else None

            match ch1, vs1, g3, vs2 with
            // "3:16"  → SingleVerse
            | Some c1, Some v1, None, _ ->
                [ SingleVerse { Book = book.OsisId; Chapter = c1; Verse = v1 } ]
            // "12:28-34"  → VerseRange same chapter
            | Some c1, Some v1, Some endNum, None ->
                [ VerseRange (
                    { Book = book.OsisId; Chapter = c1; Verse = v1 },
                    { Book = book.OsisId; Chapter = c1; Verse = endNum }) ]
            // "5:1-6:34"  → VerseRange cross-chapter
            | Some c1, Some v1, Some c2, Some v2 ->
                [ VerseRange (
                    { Book = book.OsisId; Chapter = c1; Verse = v1 },
                    { Book = book.OsisId; Chapter = c2; Verse = v2 }) ]
            // "5-6"  → two WholeChapters
            | Some c1, None, Some c2, None ->
                [ for ch in c1 .. c2 -> WholeChapter (book.OsisId, ch) ]
            // "23"  → WholeChapter
            | Some c1, None, None, _ ->
                [ WholeChapter (book.OsisId, c1) ]
            | _ -> []
        else
            // Try cross-book range: "4:1 - Matthew 1:25"
            let cm = crossBookRangeRe.Match(s)
            if cm.Success && containsLetters cm.Groups.[3].Value then
                match parseInt cm.Groups.[1].Value, parseInt cm.Groups.[2].Value, tryFindBook cm.Groups.[3].Value with
                | Some c1, Some v1, Some (endBook, endSuffix) ->
                    let endM = chapterVerseRe.Match(endSuffix.Trim())
                    if endM.Success then
                        let ch2 = parseInt endM.Groups.[1].Value
                        let vs2 = if endM.Groups.[2].Success then parseInt endM.Groups.[2].Value else None
                        match ch2, vs2 with
                        | Some c2, Some v2 ->
                            [ VerseRange (
                                { Book = book.OsisId; Chapter = c1; Verse = v1 },
                                { Book = endBook.OsisId; Chapter = c2; Verse = v2 }) ]
                        | Some c2, None ->
                            [ VerseRange (
                                { Book = book.OsisId; Chapter = c1; Verse = v1 },
                                { Book = endBook.OsisId; Chapter = c2; Verse = 999 }) ]
                        | _ -> []
                    else []
                | _ -> []
            else []

/// Regex to split a token into book-part (letters/spaces) and numeric suffix
let private bookSuffixRe = Regex(@"^([^\d]+)\s*(.*)$", RegexOptions.Compiled)

/// Try fuzzy matching on the book part and return a Suggestion if found.
let private tryFuzzyAsSuggestion (token: string) : Suggestion option =
    let t = token.Trim()
    let m = bookSuffixRe.Match(t)
    let bookPart, suffix =
        if m.Success then
            normalizeRomanPrefix (m.Groups.[1].Value.Trim()), m.Groups.[2].Value.Trim()
        else
            normalizeRomanPrefix t, ""

    match fuzzyFindBook bookPart with
    | Some (book, dist) ->
        // Guard against false positives: if no digits in the token and
        // the distance equals the max threshold, suppress the suggestion
        let maxDist =
            let len = bookPart.ToLowerInvariant().Trim().Length
            if len <= 3 then 1
            elif len <= 5 then 2
            else 3
        let hasDigits = containsDigits t
        if not hasDigits && dist >= maxDist then
            None
        else
            let suggested =
                if String.IsNullOrWhiteSpace(suffix) then book.Name
                else $"{book.Name} {suffix}"
            Some { OriginalInput = t; SuggestedRef = suggested }
    | None -> None

/// Result for a single token: either parsed refs or a suggestion
type private TokenResult =
    | Parsed of PassageRef list
    | Suggested of Suggestion

/// Parse a single reference token (no semicolons)
let private parseToken (token: string) : TokenResult =
    let t = token.Trim()
    if String.IsNullOrWhiteSpace(t) then Parsed []
    else
        match tryFindBook t with
        | Some (book, suffix) ->
            let refs = parseSuffix book suffix
            if refs.IsEmpty && containsLetters suffix then
                // The prefix match was a false positive from a short alias
                // (e.g. "mt" matched as prefix of "Mtthew", leaving "thew" as suffix)
                // Try fuzzy matching on the whole token instead
                match tryFuzzyAsSuggestion t with
                | Some s -> Suggested s
                | None -> Parsed []
            else
                Parsed refs
        | None ->
            // No prefix match at all — try fuzzy on the book part
            let m = bookSuffixRe.Match(t)
            if m.Success then
                let bookPart = normalizeRomanPrefix (m.Groups.[1].Value.Trim())
                let suffix = m.Groups.[2].Value.Trim()
                match fuzzyFindBook bookPart with
                | Some (book, dist) ->
                    let maxDist =
                        let len = bookPart.ToLowerInvariant().Trim().Length
                        if len <= 3 then 1
                        elif len <= 5 then 2
                        else 3
                    let hasDigits = containsDigits t
                    if not hasDigits && dist >= maxDist then
                        Parsed [] // Let FTS handle it
                    else
                        let refs = parseSuffix book suffix
                        if refs.IsEmpty then
                            // Could parse book but not suffix — offer as suggestion
                            let suggested =
                                if String.IsNullOrWhiteSpace(suffix) then book.Name
                                else $"{book.Name} {suffix}"
                            Suggested { OriginalInput = t; SuggestedRef = suggested }
                        else
                            Parsed refs
                | None -> Parsed []
            else Parsed []

/// Parse a bare numeric continuation segment (e.g. "5", "5-7") in the context
/// of a previously parsed book and chapter. Returns refs and updated chapter.
let private parseContinuation (book: BookId) (chapter: int) (segment: string) : PassageRef list * int =
    let s = segment.Trim()
    let m = chapterVerseRe.Match(s)
    if not m.Success then [], chapter
    else
        let g = m.Groups
        let n1 = g.[1].Value |> parseInt
        let n2 = if g.[2].Success then g.[2].Value |> parseInt else None
        let n3 = if g.[3].Success then g.[3].Value |> parseInt else None
        let n4 = if g.[4].Success then g.[4].Value |> parseInt else None

        match n1, n2, n3, n4 with
        // "5" → single verse in current chapter
        | Some v, None, None, _ ->
            [ SingleVerse { Book = book; Chapter = chapter; Verse = v } ], chapter
        // "5-7" → verse range in current chapter
        | Some v1, None, Some v2, None ->
            [ VerseRange (
                { Book = book; Chapter = chapter; Verse = v1 },
                { Book = book; Chapter = chapter; Verse = v2 }) ], chapter
        // "3:5" → explicit chapter:verse, updates chapter context
        | Some c, Some v, None, _ ->
            [ SingleVerse { Book = book; Chapter = c; Verse = v } ], c
        // "3:5-7" → chapter:verse-verse
        | Some c, Some v1, Some v2, None ->
            [ VerseRange (
                { Book = book; Chapter = c; Verse = v1 },
                { Book = book; Chapter = c; Verse = v2 }) ], c
        // "3:5-4:7" → cross-chapter range
        | Some c1, Some v1, Some c2, Some v2 ->
            [ VerseRange (
                { Book = book; Chapter = c1; Verse = v1 },
                { Book = book; Chapter = c2; Verse = v2 }) ], c2
        | _ -> [], chapter

/// Main entry point: parse a search string into a ParseResult.
/// Splits on ';' then ','. Comma-separated segments without a book name
/// are treated as continuations of the previous reference's book/chapter.
let parseSearch (searchString: string) : ParseResult =
    if String.IsNullOrWhiteSpace(searchString) then
        { Refs = []; Suggestions = [] }
    else
        let refs = ResizeArray<PassageRef>()
        let suggestions = ResizeArray<Suggestion>()
        let mutable lastBook: BookId option = None
        let mutable lastChapter = 1

        let semicolonParts = searchString.Split(';') |> Array.toList

        for semiPart in semicolonParts do
            let commaParts = semiPart.Split(',') |> Array.toList
            for commaPart in commaParts do
                let t = commaPart.Trim()
                if not (String.IsNullOrWhiteSpace(t)) then
                    if containsLetters t then
                        // Has letters → parse as a full reference
                        match parseToken t with
                        | Parsed r ->
                            refs.AddRange(r)
                            // Update context from the last parsed ref
                            match r |> List.tryLast with
                            | Some (SingleVerse v) ->
                                lastBook <- Some v.Book
                                lastChapter <- v.Chapter
                            | Some (VerseRange (_, v)) ->
                                lastBook <- Some v.Book
                                lastChapter <- v.Chapter
                            | Some (WholeChapter (b, c)) ->
                                lastBook <- Some b
                                lastChapter <- c
                            | None -> ()
                        | Suggested s -> suggestions.Add(s)
                    else
                        // No letters → continuation of previous book/chapter
                        match lastBook with
                        | Some book ->
                            let (r, newCh) = parseContinuation book lastChapter t
                            refs.AddRange(r)
                            lastChapter <- newCh
                        | None ->
                            // No context — try parsing as standalone (will likely fail gracefully)
                            match parseToken t with
                            | Parsed r -> refs.AddRange(r)
                            | Suggested s -> suggestions.Add(s)

        { Refs = Seq.toList refs; Suggestions = Seq.toList suggestions }
