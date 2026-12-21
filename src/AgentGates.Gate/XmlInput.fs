/// Reads the XML of test tools. Pure. Tests wrote it, so it can say anything.
module internal AgentGates.Gate.XmlInput

open System.IO
open System.Xml
open System.Xml.Linq

/// Most elements in each other. Real ones have about ten; reading very many takes minutes.
let private maxDepth = 100

let private settings =
    XmlReaderSettings(
        // Some tools write a document type. Nothing of it is read, and nothing is loaded.
        DtdProcessing = DtdProcessing.Ignore,
        XmlResolver = null,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true
    )

/// Goes through a document from its start to its end. `visit` gets the reader at each element, and says whether it
/// read the element itself, so that the reader is at the next node already.
let read (text: string) (visit: XmlReader -> bool) : Result<unit, string> =
    let isTooDeep () =
        use reader = XmlReader.Create(new StringReader(text), settings)
        let mutable found = false

        while not found && reader.Read() do
            found <- reader.Depth > maxDepth

        found

    // Before anything else, because `visit` can read a whole element at once.
    let readAll () =
        use reader = XmlReader.Create(new StringReader(text), settings)
        let mutable go = reader.Read()

        while go do
            let isDone = reader.NodeType = XmlNodeType.Element && visit reader
            go <- if isDone then not reader.EOF else reader.Read()

    try
        if isTooDeep () then
            Error $"it has more than {maxDepth} elements in each other"
        else
            readAll ()
            Ok()
    with :? XmlException as ex ->
        Error $"it is not valid XML: {ex.Message}"

/// The whole document, for small ones.
let load (text: string) : Result<XDocument, string> =
    // Reads all of it first, so that it is valid and not too deep.
    read text (fun _ -> false)
    |> Result.map (fun () ->
        use reader = XmlReader.Create(new StringReader(text), settings)
        XDocument.Load reader)
