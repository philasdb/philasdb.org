module PhilaSDB.Bible.OsisParser

open System
open System.Xml.Linq
open Domain

type RawVerse = {
    BookOsisId: BookId
    Chapter: int
    Verse: int
    Text: string
}

let private osisNs = XNamespace.Get("http://www.bibletechnologies.net/2003/OSIS/namespace")
let private xn localName = osisNs + localName

/// Collapse whitespace: replace runs of whitespace (including newlines) with single space, trim
let private normalizeWhitespace (s: string) =
    let mutable prev = ' '
    let sb = System.Text.StringBuilder(s.Length)
    for c in s do
        let isWs = Char.IsWhiteSpace(c)
        if isWs then
            if prev <> ' ' then sb.Append(' ') |> ignore
            prev <- ' '
        else
            sb.Append(c) |> ignore
            prev <- c
    sb.ToString().Trim()

/// Parse Book.Chapter.Verse from osisID attribute like "Gen.1.1"
let private parseOsisId (osisId: string) =
    let parts = osisId.Split('.')
    if parts.Length >= 3 then
        match Int32.TryParse(parts.[1]), Int32.TryParse(parts.[2]) with
        | (true, ch), (true, vs) -> Some (parts.[0], ch, vs)
        | _ -> None
    else None

/// Parse a canonical book division's verses from an XElement
let private parseBookElement (bookEl: XElement) (bookOsisId: BookId) : RawVerse seq =
    seq {
        // Stack-based DFS walk
        // State: (node, collecting, chapter, verse, textBuffer)
        let mutable collecting = false
        let mutable currentChapter = 0
        let mutable currentVerse = 0
        let textBuffer = System.Text.StringBuilder()

        // Use a stack of XNode lists to walk without recursion
        // Each stack frame is a list of remaining siblings to process
        let stack = System.Collections.Generic.Stack<XNode list>()
        stack.Push(bookEl.Nodes() |> Seq.toList)

        while stack.Count > 0 do
            let frame = stack.Pop()
            match frame with
            | [] -> ()
            | node :: rest ->
                stack.Push(rest)
                match node with
                | :? XElement as el ->
                    let localName = el.Name.LocalName
                    match localName with
                    | "verse" ->
                        let sId = el.Attribute(XName.Get("sID"))
                        let eId = el.Attribute(XName.Get("eID"))
                        if sId <> null then
                            // Start of verse
                            match parseOsisId sId.Value with
                            | Some (_, ch, vs) ->
                                currentChapter <- ch
                                currentVerse <- vs
                                collecting <- true
                                textBuffer.Clear() |> ignore
                            | None -> ()
                        elif eId <> null && collecting then
                            // End of verse — emit
                            let text = normalizeWhitespace (textBuffer.ToString())
                            if text.Length > 0 then
                                yield {
                                    BookOsisId = bookOsisId
                                    Chapter = currentChapter
                                    Verse = currentVerse
                                    Text = text
                                }
                            collecting <- false
                    | "chapter" ->
                        // chapter elements are milestones (sID/eID), just skip children
                        ()
                    | "transChange" when collecting ->
                        // Take the whole text value directly (don't recurse into children)
                        textBuffer.Append(el.Value) |> ignore
                    | _ when collecting ->
                        // Recurse into other elements by pushing their children
                        stack.Push(el.Nodes() |> Seq.toList)
                    | _ ->
                        // Not collecting — still recurse to find verse milestones
                        stack.Push(el.Nodes() |> Seq.toList)
                | :? XText as txt when collecting ->
                    textBuffer.Append(txt.Value) |> ignore
                | _ -> ()
    }

/// Parse all canonical books from the OSIS XML file
let parseOsis (xmlPath: string) : RawVerse seq =
    let doc = XDocument.Load(xmlPath)
    let canonicalSet = Domain.bookByOsisId |> Map.toSeq |> Seq.map fst |> Set.ofSeq

    seq {
        for bookDiv in doc.Descendants(xn "div") do
            let typeAttr = bookDiv.Attribute(XName.Get("type"))
            let canonicalAttr = bookDiv.Attribute(XName.Get("canonical"))
            let osisIdAttr = bookDiv.Attribute(XName.Get("osisID"))
            if typeAttr <> null && typeAttr.Value = "book"
               && canonicalAttr <> null && canonicalAttr.Value = "true"
               && osisIdAttr <> null
               && Set.contains osisIdAttr.Value canonicalSet then
                yield! parseBookElement bookDiv osisIdAttr.Value
    }
