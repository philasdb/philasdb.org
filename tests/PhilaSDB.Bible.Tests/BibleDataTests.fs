module PhilaSDB.Bible.Tests.BibleDataTests

open System.IO
open Xunit
open PhilaSDB.Bible

type BibleDataTests() =
    [<Fact>]
    member _.``Embedding fingerprint includes model settings and all files``() =
        let modelDir = Path.Combine(Path.GetTempPath(), $"bible-model-{System.Guid.NewGuid():N}")
        Directory.CreateDirectory modelDir |> ignore
        let pinPath = Path.Combine(modelDir, "model.json")
        let pin pooling =
            $"""{{"name":"test","files":[{{"name":"model.onnx","url":"https://example.test/model.onnx","sha256":"a"}},{{"name":"vocab.txt","url":"https://example.test/vocab.txt","sha256":"b"}}],"tokenizer":"bert","dimensions":2,"maxTokens":16,"pooling":"{pooling}","normalize":true,"queryPrefix":"","documentPrefix":""}}"""
        let fingerprint () =
            let model = BibleData.ModelPin.read pinPath
            BibleData.ModelPin.fingerprint pinPath modelDir model

        try
            File.WriteAllText(pinPath, pin "cls")
            File.WriteAllText(Path.Combine(modelDir, "model.onnx"), "model")
            File.WriteAllText(Path.Combine(modelDir, "vocab.txt"), "vocabulary")
            let original = fingerprint ()

            File.WriteAllText(pinPath, pin "mean")
            Assert.NotEqual<string>(original, fingerprint ())

            File.WriteAllText(pinPath, pin "cls")
            File.WriteAllText(Path.Combine(modelDir, "vocab.txt"), "changed vocabulary")
            Assert.NotEqual<string>(original, fingerprint ())
        finally
            Directory.Delete(modelDir, recursive = true)
