let [<Literal>]PACKAGE_METADATA = """(*
---
Name: ceplas-04-connectedData
Summary: Validates whether data and metadata in the ARC are properly connected
Description: |
    ## Critical quality criteria
    - Every annotation table contains an Input
    - Every annotation table contains an Output
    - Every annotation table contains a Protocol reference
    - ARC annotation tables are connected
    - Annotation table Input and Output cells are not empty
    - ARC annotation tables do not form a cycle (input -> output graph across all studies, assays and runs is a DAG)
MajorVersion: 1
MinorVersion: 0
PatchVersion: 1
Publish: true
Authors:
  - FullName: Dominik Brilhaus
    Email: brilhaus@hhu.de
    Affiliation: CEPLAS
    AffiliationLink: https://ceplas.eu
  - FullName: Heinrich Lukas Weil
    Email: weil@nfdi4plants.org
    Affiliation: RPTU Kaiserslautern
    AffiliationLink: http://rptu.de/startseite
Tags:
  - Name: ceplas
  - Name: quality-arc
ReleaseNotes: |
    - Upgrade ARCtrl.QueryModel dependency
    - Remove obsolete protocol function now available via ARCtrl
    - Add logic to test-report ARC load failure as critical
    - Run tables are now included in the Input / Output / Protocol checks
    - Add critical check that no Input or Output cell in any annotation table is empty
    - Add critical check that the input -> output graph across all annotation tables (studies, assays, runs) contains no cycle
---
*)"""

#r "nuget: ARCExpect.Core, 7.0.0-alpha"
#r "nuget: ARCtrl.QueryModel, 3.0.0-alpha.5"
#r "nuget: Fable.SimpleHttp"

open ARCtrl
open ARCtrl.QueryModel
open Expecto
open ARCExpect
open System.IO
open Fable.SimpleHttp
open System.Text

// Input:

let arcDir = Directory.GetCurrentDirectory()

////////////////////////

let loadedArc =
    try
        Ok (ARC.load arcDir)
    with ex ->
        Error ex.Message

let arc =
    match loadedArc with
    | Ok arc ->
        arc.MakeDataFilesAbsolute()
        arc.DataContextMapping()
        arc
    | Error _ -> ARC(identifier = "placeholder")

// Collection of all tables in the ARC together with a set of their I/O nodes
// This is used to check whether each table contains at least one overlapping I/O with any other table
// Allows duplicate table names (i.e. between multiple studies / assays)

let tableNodes = 

    let trimDataFileName (n: string) = n.TrimStart(Array.ofSeq "./")

    let tableNodeGetter (collectionID : string ) (tables : ArcTables) = 
        tables
        |> Seq.map (fun t ->
            $"'{t.Name}' in {collectionID}", 
            set [
                yield! t.InputNames |> List.map trimDataFileName
                yield! t.OutputNames |> List.map trimDataFileName
                ]
        )

    let assayTables = 
        arc.Assays
        |> Seq.collect (fun a -> tableNodeGetter $"Assay '{a.Identifier}'" a)
    let studyTables = 
        arc.Studies
        |> Seq.collect (fun s -> tableNodeGetter $"Study '{s.Identifier}'" s)
    let runTables = 
        arc.Runs
        |> Seq.collect (fun r -> tableNodeGetter $"Run '{r.Identifier}'" r)
    
    Seq.concat [
        assayTables
        studyTables
        runTables
        ]

// Process graph: nodes are I/O names, one edge (Input -> Output) per annotation table row.
// Since the same node name can be Output in one table and Input in another,
// processes are chained across all studies, assays and runs.
// Empty cells would all collapse into one node "" and create spurious chains / cycles,
// so rows with an empty Input or Output are left out of the graph and reported separately.

type ProcessEdge = { From: string; To: string; Table: string; Location: string }

let allProcessEdges =

    let nodeName (cell: CompositeCell) =
        cell.ToString().Trim().TrimStart(Array.ofSeq "./")

    let tableEdges (collectionID: string) (tables: ArcTables) =
        tables
        |> Seq.collect (fun t ->
            match t.TryGetInputColumn(), t.TryGetOutputColumn() with
            | Some i, Some o ->
                Seq.zip i.Cells o.Cells
                |> Seq.mapi (fun row (inp, out) ->
                    { From = nodeName inp
                      To = nodeName out
                      Table = $"'{t.Name}' in {collectionID}"
                      Location = $"'{t.Name}' in {collectionID}, row {row + 1}" })
            | _ -> Seq.empty
        )

    Seq.concat [
        arc.Assays |> Seq.collect (fun a -> tableEdges $"Assay '{a.Identifier}'" a)
        arc.Studies |> Seq.collect (fun s -> tableEdges $"Study '{s.Identifier}'" s)
        arc.Runs |> Seq.collect (fun r -> tableEdges $"Run '{r.Identifier}'" r)
    ]
    |> Seq.toList

let emptyIOEdges, processEdges =
    allProcessEdges |> List.partition (fun e -> e.From = "" || e.To = "")

/// Returns one cycle (as the list of edges forming it) per detected back edge, if any (DFS with colouring)
let findCycles (edges: ProcessEdge list) : ProcessEdge list list =
    let adjacency =
        edges |> List.groupBy (fun e -> e.From) |> Map.ofList
    // 0 = unvisited, 1 = on current path, 2 = done
    let state = System.Collections.Generic.Dictionary<string, int>()
    let cycles = ResizeArray<ProcessEdge list>()

    let rec visit (node: string) (path: ProcessEdge list) =
        state.[node] <- 1
        for e in adjacency |> Map.tryFind node |> Option.defaultValue [] do
            match state.TryGetValue e.To with
            | true, 1 ->
                // path is reversed (most recent edge first); cut it at the edge entering e.To
                let cyclePath = e :: path |> List.rev
                let start = cyclePath |> List.findIndex (fun x -> x.From = e.To)
                cycles.Add (cyclePath |> List.skip start)
            | true, _ -> ()
            | _ -> visit e.To (e :: path)
        state.[node] <- 2

    for node in adjacency |> Map.keys do
        if not (state.ContainsKey node) then visit node []

    List.ofSeq cycles

// Detailed per-cycle description (nodes and rows). Removed from the test report to limit the
// amount of reporting when an ARC contains many cycles; kept for debugging.
// let describeCycle (cycle: ProcessEdge list) =
//     let nodes =
//         (cycle |> List.map (fun e -> $"'{e.From}'")) @ [ $"'{cycle.Head.From}'" ]
//         |> String.concat " -> "
//     let locations = cycle |> List.map (fun e -> e.Location) |> List.distinct |> String.concat "; "
//     $"{nodes} (in {locations})"

/// Tables involved in a cycle, in chain order (consecutive duplicates collapsed),
/// rotated to start at the smallest table name so the same cycle is reported only once
let cycleTables (cycle: ProcessEdge list) =
    let tables =
        cycle
        |> List.map (fun e -> e.Table)
        |> List.fold (fun acc t -> match acc with | last :: _ when last = t -> acc | _ -> t :: acc) []
        |> List.rev
    // cyclic closure: the last edge may lie in the same table as the first
    let tables =
        match tables with
        | first :: _ :: _ when List.last tables = first -> List.take (tables.Length - 1) tables
        | _ -> tables
    let start = tables |> List.indexed |> List.minBy snd |> fst
    List.skip start tables @ List.take start tables

let describeCycleTables (tables: string list) =
    match tables with
    | [ single ] -> $"within table {single}"
    | _ -> (tables @ [ tables.Head ]) |> String.concat " -> "


// All annotation tables of the ARC incl. runs (arc.ArcTables does not contain run tables)
let allTables =
    Seq.concat [
        arc.Assays |> Seq.collect (fun a -> a |> Seq.map (fun t -> t, $"Assay '{a.Identifier}'"))
        arc.Studies |> Seq.collect (fun s -> s |> Seq.map (fun t -> t, $"Study '{s.Identifier}'"))
        arc.Runs |> Seq.collect (fun r -> r |> Seq.map (fun t -> t, $"Run '{r.Identifier}'"))
    ]
    |> Seq.toList

// Values:

let criticalCases =     
    testList "criticalCases" [

    /////////////////////////////////////////////////////////////////

    for t, collectionID in allTables do
        let tableName = $"'{t.Name}' in {collectionID}"

        // TestCase Critical: Every annotation table contains an Input
        
        testCase $"Table {tableName} contains `Input`" <| fun _ ->
                
            Expect.isGreaterThanOrEqual t.InputNames.Length 1
                $"Table {tableName} contains no Input"

        // TestCase Critical: Every annotation table contains an Output
        
        testCase $"Table {tableName} contains `Output`" <| fun _ ->
                
                Expect.isGreaterThanOrEqual t.OutputNames.Length 1
                    $"Table {tableName} contains no Output"

        // TestCase Critical: Every annotation table contains a Protocol reference

        testCase $"Table {tableName} contains `Protocol`" <| fun _ ->
            Expect.isTrue
                (t.TryGetProtocolUriColumn().IsSome || t.TryGetProtocolNameColumn().IsSome)
                $"Table {tableName} contains no 'Protocol Uri' nor 'Protocol REF' column"
    
    /////////////////////////////////////////////////////////////////

    // TestCase Critical: ARC annotation tables are connected
    for name, nodes in tableNodes do    
        
        testCase $"ARC annotation table {name} is connected"  <| fun _ ->

            let tableConnection = tableNodes |> Seq.exists (fun (n, nds) ->
                    if n <> name then
                        Set.intersect nodes nds
                        |> Seq.length
                        |> (<>) 0
                    else
                        false
                )
            
            Expect.isTrue tableConnection
                $"Annotation table {name} is not connected to any other annotation table"

    // TestCase Critical: Annotation table Input and Output cells are not empty (an empty output feeding an empty input would be a non-DAG)
    testCase "ARC annotation tables contain no empty Input or Output cells" <| fun _ ->

        Expect.isEmpty emptyIOEdges
            ("Annotation tables contain rows with empty Input or Output cell: "
             + (emptyIOEdges |> List.map (fun e -> e.Location) |> String.concat "; "))

    // TestCase Critical: ARC annotation tables do not form a cycle (input -> output graph is a DAG)
    testCase "ARC annotation tables form a directed acyclic graph" <| fun _ ->

        let cycles = findCycles processEdges

        Expect.isEmpty cycles
            ("Annotation tables contain cyclic Input -> Output chain(s) in: "
             + (cycles |> List.map cycleTables |> List.distinct |> List.map describeCycleTables |> String.concat " | "))
    ]
    

// let nonCriticalCases =
//     testList "nonCriticalCases" [
                

//     ]

let criticalValidationCases =
    match loadedArc with
    | Ok _ -> [criticalCases]
    | Error message ->
        [testCase "ARC can be loaded" <| fun _ ->
            failtest $"Failed to load ARC from '{arcDir}': {message}"]

// Execution:
Setup.ValidationPackage(
    metadata = Setup.Metadata(
        PACKAGE_METADATA,
        AVPRIndex.Frontmatter.FrontmatterLanguage.FSharpFrontmatter
        ),
    CriticalValidationCases = criticalValidationCases,
    NonCriticalValidationCases = []
)
|> Execute.ValidationPipeline(
    basePath = arcDir
)


