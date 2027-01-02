/// Sentence embeddings with ONNX Runtime: tokenize, run the model, pool the token vectors.
/// How to run a given model (tokenizer, pooling, normalization, prompts, maximum length) comes from its
/// model.json, so trying another model is a change to data/model.json rather than to code.
module PhilaSDB.Bible.Embedding

open System
open System.IO
open System.Net.Http
open System.Security.Cryptography
open Microsoft.ML.OnnxRuntime
open Microsoft.ML.Tokenizers
open PhilaSDB.Bible.BibleData

/// Turns text into vectors. The web app embeds search queries; the data builder embeds verses.
type ITextEmbedder =
    inherit IDisposable
    abstract Dimensions: int
    /// Embed search queries (with the model's query prefix)
    abstract EmbedQueries: texts: string[] -> float32[][]
    /// Embed verses (with the model's document prefix)
    abstract EmbedDocuments: texts: string[] -> float32[][]

/// A tokenizer reduced to what embedding needs: the text's ids without special tokens, the special tokens
/// around them, and the padding id
type private TextTokenizer = {
    Body: string -> int[]
    Prefix: int[]
    Suffix: int[]
    PadId: int
}

let private loadTokenizer (modelDir: string) (tokenizer: ModelPin.Tokenizer) =
    match tokenizer with
    | ModelPin.Bert ->
        // As BERT's own (uncased) tokenizer: lowercase, strip accents ("café" → "cafe"), and make every ASCII
        // symbol its own token. Microsoft.ML.Tokenizers keeps accents by default, and drops some ASCII symbols
        // ($ + < = > ^ ` | ~) or doesn't split at them ("search_query"), so symbols are looked up directly.
        let vocabPath = Path.Combine(modelDir, "vocab.txt")
        let bert = BertTokenizer.Create(vocabPath, BertOptions(LowerCaseBeforeTokenization = true, RemoveNonSpacingMarks = true))
        let isSymbol (c: char) = (c >= '!' && c <= '/') || (c >= ':' && c <= '@') || (c >= '[' && c <= '`') || (c >= '{' && c <= '~')
        // A token's id is its line number in vocab.txt
        let symbolIds =
            File.ReadLines vocabPath
            |> Seq.mapi (fun id token -> token, id)
            |> Seq.filter (fun (token, _) -> token.Length = 1 && isSymbol token[0])
            |> Map.ofSeq
        let symbolId (c: char) =
            match symbolIds.TryFind(string c) with
            | Some id -> id
            | None -> bert.UnknownTokenId
        // Text between ASCII symbols goes through the tokenizer; each symbol is its own vocabulary token
        let body (text: string) =
            let ids = ResizeArray<int>()
            let words (start: int) (stop: int) =
                if stop > start then
                    ids.AddRange(bert.EncodeToIds(text.Substring(start, stop - start), addSpecialTokens = false, considerPreTokenization = true, considerNormalization = true))
            let mutable start = 0
            for i in 0 .. text.Length - 1 do
                if isSymbol text[i] then
                    words start i
                    ids.Add(symbolId text[i])
                    start <- i + 1
            words start text.Length
            ids.ToArray()
        { Body = body
          Prefix = [| bert.ClassificationTokenId |]
          Suffix = [| bert.SeparatorTokenId |]
          PadId = bert.PaddingTokenId }
    | ModelPin.SentencePiece(addBos, addEos, padId) ->
        use stream = File.OpenRead(Path.Combine(modelDir, "tokenizer.model"))
        let sp = SentencePieceTokenizer.Create(stream, addBeginningOfSentence = false, addEndOfSentence = false)
        { Body = fun text -> sp.EncodeToIds(text, false, false, true, true) |> Seq.toArray
          Prefix = if addBos then [| sp.BeginningOfSentenceId |] else [||]
          Suffix = if addEos then [| sp.EndOfSentenceId |] else [||]
          PadId = padId }

/// Runs the model in a directory written by the data builder: model.onnx, the tokenizer file and model.json
type OnnxEmbedder(modelDir: string) =
    let model = ModelPin.read (Path.Combine(modelDir, ModelPin.fileName))
    let tokenizer = loadTokenizer modelDir model.Tokenizer
    let session = new InferenceSession(Path.Combine(modelDir, ModelPin.modelFileName))
    let hasTokenTypes = session.InputMetadata.ContainsKey "token_type_ids"

    /// Inputs besides the text ones, such as the image and audio features of a multimodal model's text
    /// path: fed as empty tensors (no rows)
    let extraInputs =
        session.InputMetadata
        |> Seq.filter (fun kv -> not (List.contains kv.Key [ "input_ids"; "attention_mask"; "token_type_ids" ]))
        |> Seq.map (fun kv ->
            let shape = kv.Value.Dimensions |> Array.map (fun d -> if d < 0 then 0L else int64 d)
            if kv.Value.ElementType = typeof<float32> then kv.Key, (fun () -> OrtValue.CreateTensorValueFromMemory(Array.empty<float32>, shape))
            elif kv.Value.ElementType = typeof<int64> then kv.Key, (fun () -> OrtValue.CreateTensorValueFromMemory(Array.empty<int64>, shape))
            else failwith $"The model has an input '{kv.Key}' of type {kv.Value.ElementType.Name} the embedder can't fill")
        |> Seq.toArray

    let outputName =
        match model.Pooling with
        | ModelPin.ModelOutput name -> name
        | _ when session.OutputMetadata.ContainsKey "last_hidden_state" -> "last_hidden_state"
        | _ -> Seq.head session.OutputMetadata.Keys

    /// Special tokens around the text's ids, without truncating
    let tokens (text: string) : int[] = Array.concat [ tokenizer.Prefix; tokenizer.Body text; tokenizer.Suffix ]

    /// Within MaxTokens, keeping the special tokens at the end
    let truncate (ids: int[]) =
        if ids.Length <= model.MaxTokens then ids
        else
            let suffix = tokenizer.Suffix.Length
            Array.append ids[.. model.MaxTokens - suffix - 1] ids[ids.Length - suffix ..]

    /// One batch, padded only to its longest input. Padding is masked out, so a text's vector doesn't
    /// depend on what it's batched with.
    let embed (texts: string[]) : float32[][] =
        if texts.Length = 0 then [||]
        else
            let inputs = texts |> Array.map (tokens >> truncate)
            let batch = inputs.Length
            let length = inputs |> Array.map _.Length |> Array.max
            let ids = Array.create (batch * length) (int64 tokenizer.PadId)
            let mask = Array.zeroCreate<int64> (batch * length)
            for b in 0 .. batch - 1 do
                for t in 0 .. inputs[b].Length - 1 do
                    ids[b * length + t] <- int64 (inputs[b][t])
                    mask[b * length + t] <- 1L

            let shape = [| int64 batch; int64 length |]
            let named = ResizeArray<string * OrtValue>()
            try
                named.Add("input_ids", OrtValue.CreateTensorValueFromMemory(ids, shape))
                named.Add("attention_mask", OrtValue.CreateTensorValueFromMemory(mask, shape))
                if hasTokenTypes then
                    named.Add("token_type_ids", OrtValue.CreateTensorValueFromMemory(Array.zeroCreate<int64> (batch * length), shape))
                for name, create in extraInputs do
                    named.Add(name, create ())
                use runOptions = new RunOptions()
                use outputs = session.Run(runOptions, named |> Seq.map fst |> Seq.toArray, named |> Seq.map snd |> Seq.toArray, [| outputName |])
                let dims = model.Dimensions
                let vectors = Array.init batch (fun _ -> Array.zeroCreate<float32> dims)
                // Plain loops: the span can't be captured by a closure (an array comprehension makes one)
                let output = outputs[0].GetTensorDataAsSpan<float32>()
                match model.Pooling with
                | ModelPin.ModelOutput _ ->
                    // [batch, dimensions]
                    if output.Length <> batch * dims then
                        failwith $"The model's {outputName} isn't [batch, {dims}]; check dimensions in model.json"
                    for b in 0 .. batch - 1 do
                        output.Slice(b * dims, dims).CopyTo(Span vectors[b])
                | ModelPin.Cls ->
                    // [batch, length, dimensions]
                    if output.Length <> batch * length * dims then
                        failwith $"The model's {outputName} isn't [batch, tokens, {dims}]; check dimensions in model.json"
                    for b in 0 .. batch - 1 do
                        output.Slice(b * length * dims, dims).CopyTo(Span vectors[b])
                | ModelPin.Mean ->
                    if output.Length <> batch * length * dims then
                        failwith $"The model's {outputName} isn't [batch, tokens, {dims}]; check dimensions in model.json"
                    for b in 0 .. batch - 1 do
                        let vector = vectors[b]
                        let used = inputs[b].Length
                        for t in 0 .. used - 1 do
                            let token = output.Slice((b * length + t) * dims, dims)
                            for d in 0 .. dims - 1 do
                                vector[d] <- vector[d] + token[d]
                        for d in 0 .. dims - 1 do
                            vector[d] <- vector[d] / float32 used
                if model.Normalize then
                    for vector in vectors do
                        let mutable sum = 0.0f
                        for d in 0 .. dims - 1 do
                            sum <- sum + vector[d] * vector[d]
                        let norm = sqrt sum
                        if norm > 0.0f then
                            for d in 0 .. dims - 1 do
                                vector[d] <- vector[d] / norm
                vectors
            finally
                for _, value in named do
                    value.Dispose()

    member _.Model = model

    /// Token ids of a verse with its prefix and special tokens, before any truncation
    member _.DocumentTokens(text: string) = tokens (model.DocumentPrefix + text)

    /// Token ids of a search query with its prefix and special tokens, before any truncation
    member _.QueryTokens(text: string) = tokens (model.QueryPrefix + text)

    /// Tokens a verse takes with its prefix and special tokens, before any truncation
    member this.DocumentTokenCount(text: string) = this.DocumentTokens(text).Length

    interface ITextEmbedder with
        member _.Dimensions = model.Dimensions
        member _.EmbedQueries texts = texts |> Array.map (fun t -> model.QueryPrefix + t) |> embed
        member _.EmbedDocuments texts = texts |> Array.map (fun t -> model.DocumentPrefix + t) |> embed
        member _.Dispose() = session.Dispose()

/// Downloading a model's files into a model directory
module ModelFiles =
    let sha256File (path: string) =
        use stream = File.OpenRead path
        Convert.ToHexStringLower(SHA256.HashData stream)

    /// Download one file and check its sha256; false if it's optional and doesn't exist
    let private download (http: HttpClient) (file: ModelPin.ModelFile) (target: string) (log: string -> unit) =
        task {
            log $"  downloading {file.Name} from {file.Url}"
            let partial = target + ".partial"
            use! response = http.GetAsync(file.Url, HttpCompletionOption.ResponseHeadersRead)
            if file.Optional && response.StatusCode = Net.HttpStatusCode.NotFound then
                log $"  {file.Name}: not found, skipped (optional)"
                return false
            else
                if not response.IsSuccessStatusCode then
                    failwith $"{file.Url}: HTTP {int response.StatusCode} {response.ReasonPhrase}"
                do!
                    task {
                        use! source = response.Content.ReadAsStreamAsync()
                        use output = File.Create partial
                        do! source.CopyToAsync output
                    }
                let actual = sha256File partial
                match file.Sha256 with
                | Some expected when actual <> expected ->
                    File.Delete partial
                    failwith $"{file.Name} from {file.Url} has sha256 {actual}, but the model pin has {expected}"
                | Some _ -> ()
                | None -> log $"  {file.Name}: sha256 {actual} (not pinned)"
                File.Move(partial, target, overwrite = true)
                return true
        }

    /// Make modelDir hold the files in the pin, downloading only what's missing or different, and copy the
    /// pin there so the directory describes itself. With requirePinned, every file must have a sha256.
    let fetch (pinPath: string) (modelDir: string) (requirePinned: bool) (log: string -> unit) =
        task {
            let model = ModelPin.read pinPath
            if requirePinned then
                for file in model.Files do
                    if file.Sha256.IsNone then failwith $"{pinPath}: {file.Name} has no sha256"
            Directory.CreateDirectory modelDir |> ignore
            use http = new HttpClient(Timeout = TimeSpan.FromMinutes 30.0)
            http.DefaultRequestHeaders.UserAgent.ParseAdd "PhilaSDB.Bible"
            for file in model.Files do
                let target = Path.Combine(modelDir, file.Name)
                let upToDate =
                    File.Exists target
                    && (match file.Sha256 with
                        | Some sha -> sha256File target = sha
                        | None -> true)
                if upToDate then log $"  {file.Name} up to date"
                else
                    let! _ = download http file target log
                    ()
            File.Copy(pinPath, Path.Combine(modelDir, ModelPin.fileName), overwrite = true)
            return model
        }
