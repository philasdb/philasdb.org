module PhilaSDB.Web.OsisBible

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.RegularExpressions
open System.Xml

type BibleVerse = { Verse: int; Text: string }

let private bookNameToAbbreviation =
    dict
        [ "Genesis", "Gen"
          "Exodus", "Exod"
          "Leviticus", "Lev"
          "Numbers", "Num"
          "Deuteronomy", "Deut"
          "Joshua", "Josh"
          "Judges", "Judg"
          "Ruth", "Ruth"
          "1 Samuel", "1Sam"
          "2 Samuel", "2Sam"
          "1 Kings", "1Kgs"
          "2 Kings", "2Kgs"
          "1 Chronicles", "1Chr"
          "2 Chronicles", "2Chr"
          "Ezra", "Ezra"
          "Nehemiah", "Neh"
          "Esther", "Esth"
          "Job", "Job"
          "Psalms", "Ps"
          "Psalm", "Ps"
          "Proverbs", "Prov"
          "Ecclesiastes", "Eccl"
          "Song of Solomon", "Song"
          "Isaiah", "Isa"
          "Jeremiah", "Jer"
          "Lamentations", "Lam"
          "Ezekiel", "Ezek"
          "Daniel", "Dan"
          "Hosea", "Hos"
          "Joel", "Joel"
          "Amos", "Amos"
          "Obadiah", "Obad"
          "Jonah", "Jonah"
          "Micah", "Mic"
          "Nahum", "Nah"
          "Habakkuk", "Hab"
          "Zephaniah", "Zeph"
          "Haggai", "Hag"
          "Zechariah", "Zech"
          "Malachi", "Mal"
          "Matthew", "Matt"
          "Mark", "Mark"
          "Luke", "Luke"
          "John", "John"
          "Acts", "Acts"
          "Romans", "Rom"
          "1 Corinthians", "1Cor"
          "2 Corinthians", "2Cor"
          "Galatians", "Gal"
          "Ephesians", "Eph"
          "Philippians", "Phil"
          "Colossians", "Col"
          "1 Thessalonians", "1Thess"
          "2 Thessalonians", "2Thess"
          "1 Timothy", "1Tim"
          "2 Timothy", "2Tim"
          "Titus", "Titus"
          "Philemon", "Phlm"
          "Hebrews", "Heb"
          "James", "Jas"
          "1 Peter", "1Pet"
          "2 Peter", "2Pet"
          "1 John", "1John"
          "2 John", "2John"
          "3 John", "3John"
          "Jude", "Jude"
          "Revelation", "Rev" ]

let private whitespaceRegex = Regex(@"\s+", RegexOptions.Compiled)

let private refRegex =
    Regex(@"^([1-3]?\s*[A-Za-z]+(?:\s+[A-Za-z]+)*)\s+(\d+):(\d+)[a-z]?(?:-(\d+)[a-z]?)?$", RegexOptions.Compiled)

type OsisBibleStore(osisPath: string) =
    let verses = Dictionary<string, string>(StringComparer.Ordinal)

    do
        if File.Exists(osisPath) then
            let settings = XmlReaderSettings(DtdProcessing = DtdProcessing.Ignore, IgnoreComments = true)
            use reader = XmlReader.Create(osisPath, settings)
            let mutable currentOsisId: string option = None
            let buffer = StringBuilder()

            let flush () =
                match currentOsisId with
                | Some osisId ->
                    let cleaned = whitespaceRegex.Replace(buffer.ToString(), " ").Trim()
                    if not (String.IsNullOrEmpty(cleaned)) then
                        verses[osisId] <- cleaned
                | None -> ()
                buffer.Clear() |> ignore
                currentOsisId <- None

            while reader.Read() do
                match reader.NodeType with
                | XmlNodeType.Element when reader.LocalName = "verse" ->
                    let sId = reader.GetAttribute("sID")
                    let eId = reader.GetAttribute("eID")
                    let osisId = reader.GetAttribute("osisID")

                    if not (String.IsNullOrEmpty(eId)) then
                        flush ()
                    elif not (String.IsNullOrEmpty(sId)) && not (String.IsNullOrEmpty(osisId)) then
                        flush ()
                        currentOsisId <- Some osisId
                | XmlNodeType.Text
                | XmlNodeType.SignificantWhitespace
                | XmlNodeType.CDATA ->
                    if currentOsisId.IsSome then
                        buffer.Append(reader.Value) |> ignore
                | _ -> ()

            flush ()

    member _.GetPassage(reference: string) : BibleVerse list =
        if String.IsNullOrWhiteSpace(reference) then
            []
        else
            let results = ResizeArray<BibleVerse>()

            for part in reference.Split(';', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries) do
                let m = refRegex.Match(part)
                if m.Success then
                    let bookName = m.Groups[1].Value.Trim()
                    let book =
                        match bookNameToAbbreviation.TryGetValue(bookName) with
                        | true, abbr -> abbr
                        | false, _ -> bookName

                    let chapter = Int32.Parse(m.Groups[2].Value)
                    let startVerse = Int32.Parse(m.Groups[3].Value)
                    let endVerse =
                        if m.Groups[4].Success then
                            Int32.Parse(m.Groups[4].Value)
                        else
                            startVerse

                    for v in startVerse .. endVerse do
                        let key = $"{book}.{chapter}.{v}"
                        match verses.TryGetValue(key) with
                        | true, text -> results.Add({ Verse = v; Text = text })
                        | false, _ -> ()

            results |> Seq.toList
