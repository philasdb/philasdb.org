module PhilaSDB.Bible.Domain

type BookId = string  // OSIS IDs: "Gen", "Matt", "1John", "Ps"

type BookInfo = {
    OsisId: BookId
    Name: string
    ShortName: string
    Aliases: string list
    BookOrder: int
}

type VerseRef = { Book: BookId; Chapter: int; Verse: int }

type PassageRef =
    | SingleVerse of VerseRef
    | VerseRange of VerseRef * VerseRef
    | WholeChapter of BookId * int

type ParsedVerse = {
    Book: BookId
    BookName: string
    Chapter: int
    Verse: int
    Text: string
}

type Passage = {
    Reference: string
    Verses: ParsedVerse list
}

type SearchResult = {
    BookName: string
    Chapter: int
    Verse: int
    Text: string
    Reference: string
}

type Suggestion = {
    OriginalInput: string
    SuggestedRef: string
}

type ParseResult = {
    Refs: PassageRef list
    Suggestions: Suggestion list
}

// All 66 canonical books
let allBooks = [
    { OsisId = "Gen";   Name = "Genesis";           ShortName = "Gen";   BookOrder = 1;  Aliases = ["genesis"; "gen"; "ge"; "gn"] }
    { OsisId = "Exod";  Name = "Exodus";            ShortName = "Exod";  BookOrder = 2;  Aliases = ["exodus"; "exod"; "exo"; "ex"] }
    { OsisId = "Lev";   Name = "Leviticus";         ShortName = "Lev";   BookOrder = 3;  Aliases = ["leviticus"; "lev"; "le"; "lv"] }
    { OsisId = "Num";   Name = "Numbers";            ShortName = "Num";   BookOrder = 4;  Aliases = ["numbers"; "num"; "nu"; "nm"; "nb"] }
    { OsisId = "Deut";  Name = "Deuteronomy";        ShortName = "Deut";  BookOrder = 5;  Aliases = ["deuteronomy"; "deut"; "deu"; "dt"; "de"] }
    { OsisId = "Josh";  Name = "Joshua";             ShortName = "Josh";  BookOrder = 6;  Aliases = ["joshua"; "josh"; "jos"; "jsh"] }
    { OsisId = "Judg";  Name = "Judges";             ShortName = "Judg";  BookOrder = 7;  Aliases = ["judges"; "judg"; "jdg"; "jg"; "jdgs"] }
    { OsisId = "Ruth";  Name = "Ruth";               ShortName = "Ruth";  BookOrder = 8;  Aliases = ["ruth"; "rut"; "ru"] }
    { OsisId = "1Sam";  Name = "1 Samuel";           ShortName = "1 Sam"; BookOrder = 9;  Aliases = ["1 samuel"; "1samuel"; "1sam"; "1sa"; "i samuel"; "1st samuel"; "first samuel"; "i sam"] }
    { OsisId = "2Sam";  Name = "2 Samuel";           ShortName = "2 Sam"; BookOrder = 10; Aliases = ["2 samuel"; "2samuel"; "2sam"; "2sa"; "ii samuel"; "2nd samuel"; "second samuel"; "ii sam"] }
    { OsisId = "1Kgs";  Name = "1 Kings";            ShortName = "1 Kgs"; BookOrder = 11; Aliases = ["1 kings"; "1kings"; "1kgs"; "1ki"; "i kings"; "1st kings"; "first kings"; "i kgs"] }
    { OsisId = "2Kgs";  Name = "2 Kings";            ShortName = "2 Kgs"; BookOrder = 12; Aliases = ["2 kings"; "2kings"; "2kgs"; "2ki"; "ii kings"; "2nd kings"; "second kings"; "ii kgs"] }
    { OsisId = "1Chr";  Name = "1 Chronicles";       ShortName = "1 Chr"; BookOrder = 13; Aliases = ["1 chronicles"; "1chronicles"; "1chr"; "1ch"; "i chronicles"; "1st chronicles"; "first chronicles"; "i chr"] }
    { OsisId = "2Chr";  Name = "2 Chronicles";       ShortName = "2 Chr"; BookOrder = 14; Aliases = ["2 chronicles"; "2chronicles"; "2chr"; "2ch"; "ii chronicles"; "2nd chronicles"; "second chronicles"; "ii chr"] }
    { OsisId = "Ezra";  Name = "Ezra";               ShortName = "Ezra";  BookOrder = 15; Aliases = ["ezra"; "ezr"] }
    { OsisId = "Neh";   Name = "Nehemiah";           ShortName = "Neh";   BookOrder = 16; Aliases = ["nehemiah"; "neh"; "ne"] }
    { OsisId = "Esth";  Name = "Esther";             ShortName = "Esth";  BookOrder = 17; Aliases = ["esther"; "esth"; "est"; "es"] }
    { OsisId = "Job";   Name = "Job";                ShortName = "Job";   BookOrder = 18; Aliases = ["job"; "jb"] }
    { OsisId = "Ps";    Name = "Psalms";             ShortName = "Ps";    BookOrder = 19; Aliases = ["psalms"; "psalm"; "ps"; "psa"; "psm"; "pss"] }
    { OsisId = "Prov";  Name = "Proverbs";           ShortName = "Prov";  BookOrder = 20; Aliases = ["proverbs"; "prov"; "pro"; "prv"; "pr"] }
    { OsisId = "Eccl";  Name = "Ecclesiastes";       ShortName = "Eccl";  BookOrder = 21; Aliases = ["ecclesiastes"; "eccl"; "ecc"; "ec"; "qoh"; "qoheleth"] }
    { OsisId = "Song";  Name = "Song of Solomon";    ShortName = "Song";  BookOrder = 22; Aliases = ["song of solomon"; "song of songs"; "song"; "sos"; "ss"; "canticles"; "cant"; "canticle of canticles"] }
    { OsisId = "Isa";   Name = "Isaiah";             ShortName = "Isa";   BookOrder = 23; Aliases = ["isaiah"; "isa"; "is"] }
    { OsisId = "Jer";   Name = "Jeremiah";           ShortName = "Jer";   BookOrder = 24; Aliases = ["jeremiah"; "jer"; "je"; "jr"] }
    { OsisId = "Lam";   Name = "Lamentations";       ShortName = "Lam";   BookOrder = 25; Aliases = ["lamentations"; "lam"; "la"] }
    { OsisId = "Ezek";  Name = "Ezekiel";            ShortName = "Ezek";  BookOrder = 26; Aliases = ["ezekiel"; "ezek"; "eze"; "ezk"] }
    { OsisId = "Dan";   Name = "Daniel";             ShortName = "Dan";   BookOrder = 27; Aliases = ["daniel"; "dan"; "da"; "dn"] }
    { OsisId = "Hos";   Name = "Hosea";              ShortName = "Hos";   BookOrder = 28; Aliases = ["hosea"; "hos"; "ho"] }
    { OsisId = "Joel";  Name = "Joel";               ShortName = "Joel";  BookOrder = 29; Aliases = ["joel"; "joe"; "jl"] }
    { OsisId = "Amos";  Name = "Amos";               ShortName = "Amos";  BookOrder = 30; Aliases = ["amos"; "amo"; "am"] }
    { OsisId = "Obad";  Name = "Obadiah";            ShortName = "Obad";  BookOrder = 31; Aliases = ["obadiah"; "obad"; "oba"; "ob"] }
    { OsisId = "Jonah"; Name = "Jonah";              ShortName = "Jonah"; BookOrder = 32; Aliases = ["jonah"; "jon"; "jnh"] }
    { OsisId = "Mic";   Name = "Micah";              ShortName = "Mic";   BookOrder = 33; Aliases = ["micah"; "mic"; "mi"] }
    { OsisId = "Nah";   Name = "Nahum";              ShortName = "Nah";   BookOrder = 34; Aliases = ["nahum"; "nah"; "na"] }
    { OsisId = "Hab";   Name = "Habakkuk";           ShortName = "Hab";   BookOrder = 35; Aliases = ["habakkuk"; "hab"; "hb"] }
    { OsisId = "Zeph";  Name = "Zephaniah";          ShortName = "Zeph";  BookOrder = 36; Aliases = ["zephaniah"; "zeph"; "zep"; "zp"] }
    { OsisId = "Hag";   Name = "Haggai";             ShortName = "Hag";   BookOrder = 37; Aliases = ["haggai"; "hag"; "hg"] }
    { OsisId = "Zech";  Name = "Zechariah";          ShortName = "Zech";  BookOrder = 38; Aliases = ["zechariah"; "zech"; "zec"; "zc"] }
    { OsisId = "Mal";   Name = "Malachi";            ShortName = "Mal";   BookOrder = 39; Aliases = ["malachi"; "mal"; "ml"] }
    { OsisId = "Matt";  Name = "Matthew";            ShortName = "Matt";  BookOrder = 40; Aliases = ["matthew"; "matt"; "mat"; "mt"] }
    { OsisId = "Mark";  Name = "Mark";               ShortName = "Mark";  BookOrder = 41; Aliases = ["mark"; "mar"; "mrk"; "mk"; "mr"] }
    { OsisId = "Luke";  Name = "Luke";               ShortName = "Luke";  BookOrder = 42; Aliases = ["luke"; "luk"; "lk"] }
    { OsisId = "John";  Name = "John";               ShortName = "John";  BookOrder = 43; Aliases = ["john"; "jhn"; "jn"] }
    { OsisId = "Acts";  Name = "Acts";               ShortName = "Acts";  BookOrder = 44; Aliases = ["acts"; "act"; "ac"] }
    { OsisId = "Rom";   Name = "Romans";             ShortName = "Rom";   BookOrder = 45; Aliases = ["romans"; "rom"; "ro"; "rm"] }
    { OsisId = "1Cor";  Name = "1 Corinthians";      ShortName = "1 Cor"; BookOrder = 46; Aliases = ["1 corinthians"; "1corinthians"; "1cor"; "1co"; "i corinthians"; "1st corinthians"; "first corinthians"; "i cor"] }
    { OsisId = "2Cor";  Name = "2 Corinthians";      ShortName = "2 Cor"; BookOrder = 47; Aliases = ["2 corinthians"; "2corinthians"; "2cor"; "2co"; "ii corinthians"; "2nd corinthians"; "second corinthians"; "ii cor"] }
    { OsisId = "Gal";   Name = "Galatians";          ShortName = "Gal";   BookOrder = 48; Aliases = ["galatians"; "gal"; "ga"] }
    { OsisId = "Eph";   Name = "Ephesians";          ShortName = "Eph";   BookOrder = 49; Aliases = ["ephesians"; "eph"; "ep"] }
    { OsisId = "Phil";  Name = "Philippians";        ShortName = "Phil";  BookOrder = 50; Aliases = ["philippians"; "phil"; "php"; "pp"] }
    { OsisId = "Col";   Name = "Colossians";         ShortName = "Col";   BookOrder = 51; Aliases = ["colossians"; "col"; "co"] }
    { OsisId = "1Thess"; Name = "1 Thessalonians";   ShortName = "1 Thess"; BookOrder = 52; Aliases = ["1 thessalonians"; "1thessalonians"; "1thess"; "1th"; "i thessalonians"; "1st thessalonians"; "first thessalonians"; "i thess"] }
    { OsisId = "2Thess"; Name = "2 Thessalonians";   ShortName = "2 Thess"; BookOrder = 53; Aliases = ["2 thessalonians"; "2thessalonians"; "2thess"; "2th"; "ii thessalonians"; "2nd thessalonians"; "second thessalonians"; "ii thess"] }
    { OsisId = "1Tim";  Name = "1 Timothy";          ShortName = "1 Tim"; BookOrder = 54; Aliases = ["1 timothy"; "1timothy"; "1tim"; "1ti"; "i timothy"; "1st timothy"; "first timothy"; "i tim"] }
    { OsisId = "2Tim";  Name = "2 Timothy";          ShortName = "2 Tim"; BookOrder = 55; Aliases = ["2 timothy"; "2timothy"; "2tim"; "2ti"; "ii timothy"; "2nd timothy"; "second timothy"; "ii tim"] }
    { OsisId = "Titus"; Name = "Titus";              ShortName = "Titus"; BookOrder = 56; Aliases = ["titus"; "tit"; "ti"] }
    { OsisId = "Phlm";  Name = "Philemon";           ShortName = "Phlm";  BookOrder = 57; Aliases = ["philemon"; "phlm"; "phm"; "pm"] }
    { OsisId = "Heb";   Name = "Hebrews";            ShortName = "Heb";   BookOrder = 58; Aliases = ["hebrews"; "heb"; "he"] }
    { OsisId = "Jas";   Name = "James";              ShortName = "Jas";   BookOrder = 59; Aliases = ["james"; "jas"; "jm"] }
    { OsisId = "1Pet";  Name = "1 Peter";            ShortName = "1 Pet"; BookOrder = 60; Aliases = ["1 peter"; "1peter"; "1pet"; "1pe"; "i peter"; "1st peter"; "first peter"; "i pet"] }
    { OsisId = "2Pet";  Name = "2 Peter";            ShortName = "2 Pet"; BookOrder = 61; Aliases = ["2 peter"; "2peter"; "2pet"; "2pe"; "ii peter"; "2nd peter"; "second peter"; "ii pet"] }
    { OsisId = "1John"; Name = "1 John";             ShortName = "1 Jn";  BookOrder = 62; Aliases = ["1 john"; "1john"; "1jn"; "1jo"; "i john"; "1st john"; "first john"; "i jn"] }
    { OsisId = "2John"; Name = "2 John";             ShortName = "2 Jn";  BookOrder = 63; Aliases = ["2 john"; "2john"; "2jn"; "2jo"; "ii john"; "2nd john"; "second john"; "ii jn"] }
    { OsisId = "3John"; Name = "3 John";             ShortName = "3 Jn";  BookOrder = 64; Aliases = ["3 john"; "3john"; "3jn"; "3jo"; "iii john"; "3rd john"; "third john"; "iii jn"] }
    { OsisId = "Jude";  Name = "Jude";               ShortName = "Jude";  BookOrder = 65; Aliases = ["jude"; "jud"] }
    { OsisId = "Rev";   Name = "Revelation";         ShortName = "Rev";   BookOrder = 66; Aliases = ["revelation"; "rev"; "re"; "the revelation"; "apocalypse"] }
]

let bookByOsisId: Map<BookId, BookInfo> =
    allBooks |> List.map (fun b -> b.OsisId, b) |> Map.ofList

/// BookOrder (1 = Genesis … 66 = Revelation) → BookInfo
let bookByOrder: Map<int, BookInfo> =
    allBooks |> List.map (fun b -> b.BookOrder, b) |> Map.ofList

/// All aliases lowercased → BookInfo
let bookByAlias: Map<string, BookInfo> =
    allBooks
    |> List.collect (fun b -> b.Aliases |> List.map (fun a -> a.ToLowerInvariant(), b))
    |> Map.ofList

/// Unified lookup: lowercased slug → (BookInfo * isCanonical)
let bookBySlug: Map<string, BookInfo * bool> =
    let aliasEntries = allBooks |> List.collect (fun b -> b.Aliases |> List.map (fun a -> a.ToLowerInvariant(), (b, false)))
    let osisEntries = allBooks |> List.map (fun b -> b.OsisId.ToLowerInvariant(), (b, true))
    aliasEntries @ osisEntries |> Map.ofList

/// Resolve a BookId to its display name, falling back to the raw ID
let bookName (bookId: BookId) =
    match bookByOsisId |> Map.tryFind bookId with
    | Some b -> b.Name
    | None -> bookId

/// All canonical book OSIS IDs in order
let canonicalBookIds: BookId list =
    allBooks |> List.sortBy (fun b -> b.BookOrder) |> List.map (fun b -> b.OsisId)

/// Book names + aliases for client-side autocomplete
let allBookAutocompleteData =
    allBooks |> List.map (fun b -> {| name = b.Name; aliases = b.Aliases |})
