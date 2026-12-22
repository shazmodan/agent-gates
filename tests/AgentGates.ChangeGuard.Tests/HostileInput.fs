/// Measures scans of hostile input in a way that works while other tests run.
module AgentGates.ChangeGuard.Tests.HostileInput

open System
open System.Diagnostics
open System.Threading
open Expecto
open AgentGates.ChangeGuard
open AgentGates.ChangeGuard.Model

/// Runs the tests for a language one after the other, but next to the rest of the suite,
/// which mostly waits for git.
/// Not all at once: garbage collection walks every stack, and these tests make stacks of several
/// hundred thousand frames, so together they take many times longer than in turn.
let oneAtATime (language: string) (tests: Test) : Test =
    testSequencedGroup ("hostile " + language) tests

/// Short enough for tests of input that is given up on.
let shortLimit = TimeSpan.FromSeconds 1.0

/// Most memory that one scan may allocate.
let private maxAllocated = 8_000_000_000L

/// Runs a function on a thread with a stack of this size.
let withStack (megabytes: int) (work: unit -> 'T) : 'T =
    let completion = Threading.Tasks.TaskCompletionSource<'T>()

    let body () =
        try
            completion.SetResult(work ())
        with ex ->
            completion.SetException ex

    let thread = Thread(body, megabytes * 1024 * 1024)
    thread.Start()
    completion.Task.GetAwaiter().GetResult()

/// Scans with the real time limit, checks the time, and gives the memory that was allocated too.
/// Memory is counted on the scanning thread, because a count for the whole process would include
/// other tests. `scanText` is the part of a scanner that runs on that thread.
let private scanInTime
    (scanText: string -> string -> CancellationToken -> (Occurrence list -> unit) -> FileScan)
    (path: string)
    (source: string)
    : FileScan * int64 =
    let allocated = ref 0L
    use finished = new ManualResetEventSlim()
    let watch = Stopwatch.StartNew()

    let result =
        Scanning.scanWithin Scanning.parseTimeout (fun cancellation report ->
            let before = GC.GetAllocatedBytesForCurrentThread()

            try
                scanText path source cancellation report
            finally
                allocated.Value <- GC.GetAllocatedBytesForCurrentThread() - before
                finished.Set())

    Expect.isLessThan watch.Elapsed (TimeSpan.FromSeconds 25.0) "time"
    // After a timeout the thread ends as soon as it leaves the parser.
    Expect.isTrue (finished.Wait(TimeSpan.FromSeconds 60.0)) "the thread ended"
    result, allocated.Value

/// Scans with the real time limit and checks time and memory.
let expectBounded scanText (path: string) (source: string) : FileScan =
    let result, allocated = scanInTime scanText path source
    Expect.isLessThan allocated maxAllocated "memory"
    result

/// For input that only the time limit ends: checks that it does. What is allocated until then
/// depends on the speed of the machine, so it is not checked.
let expectTimedOut scanText (path: string) (source: string) : unit =
    let result, _ = scanInTime scanText path source
    Expect.isTrue result.TimedOut "the time limit ended it"
