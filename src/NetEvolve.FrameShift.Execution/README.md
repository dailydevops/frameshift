# NetEvolve.FrameShift.Execution

[![NuGet Version](https://img.shields.io/nuget/v/NetEvolve.FrameShift.Execution.svg)](https://www.nuget.org/packages/NetEvolve.FrameShift.Execution/)
[![NuGet Downloads](https://img.shields.io/nuget/dt/NetEvolve.FrameShift.Execution.svg)](https://www.nuget.org/packages/NetEvolve.FrameShift.Execution/)
[![License](https://img.shields.io/github/license/dailydevops/frameshift.svg)](https://github.com/dailydevops/frameshift/blob/main/LICENSE)

`frameshift` is a .NET tool that runs execution-based mutation verification: it compiles the
mutants of the production sources, runs the already-built test project against each of them, and
reports whether the test suite actually kills it. Where the
[`NetEvolve.FrameShift`](https://www.nuget.org/packages/NetEvolve.FrameShift/) analyzer answers
"is this mutation point reachable from any test" at build time without executing anything, this
tool answers the stronger question - "does the test suite actually fail" - by running the tests
for real, against every generated mutant.

## Features

- Real execution, not static reachability - every mutant is compiled and the already-built test
  project's own test host is run against it as a real subprocess of its own, so the verdict is "did a test
  actually fail", not an approximation.
- Test-framework agnostic - the test host is run as its own runner would and judged by its process exit code,
  so any framework works unmodified whose test project is a test host of its own, see
  [Unsupported test projects](#unsupported-test-projects).
- On Microsoft.Testing.Platform, a mutant runs only the tests that reach it, see
  [Tests per mutant](#tests-per-mutant).
- No project re-evaluation - only the production source files given on the command line are
  recompiled, referencing whatever already sits in the test project's build output, so a full run
  needs no MSBuild or SDK resolution step of its own.
- Reuses the same mutation operators as the [`NetEvolve.FrameShift`](https://www.nuget.org/packages/NetEvolve.FrameShift/)
  analyzer, so a mutant produced here is the same mutant that analyzer would have reported as a
  gap.
- A provably equivalent mutant is not executed, see [Equivalent mutants](#equivalent-mutants).
- A mutant no test executes is not executed either, see [Mutants no test executes](#mutants-no-test-executes).
- Neither is a mutant whose value never differs, see [Mutants that never change a value](#mutants-that-never-change-a-value).
- A mutant run stops at the first failing test, see [Stopping at the first failure](#stopping-at-the-first-failure).
- Mutants that are provably the same program are executed once, see [Identical mutants](#identical-mutants).
- A mutant that fails to recompile is reported as its own outcome (`Build failed`) instead of being
  silently skipped or counted as killed.
- A configurable per-mutant timeout reports a hung test host as `Timed out` instead of blocking the
  run indefinitely.
- Every test host has a [memory limit](#memory-limit-per-test-host), so a mutant that allocates without end does
  not exhaust the machine.
- Aggregates every mutant's verdict into a single mutation score, alongside the per-mutant
  breakdown that produced it.
- An end-of-run report lists exactly what needs attention next - survived mutants (missing test
  coverage), build failures, and timeouts - as plain console text, a self-contained HTML document,
  GitHub-flavored Markdown, or a GitHub Actions job summary.

## Installation

### .NET CLI (global tool)

```bash
dotnet tool install --global NetEvolve.FrameShift.Execution
```

### .NET CLI (local tool)

```bash
dotnet tool install --local NetEvolve.FrameShift.Execution
```

## Quick Start

1. Build the test project whose test host should run against every mutant, for example
   `dotnet build tests/Calculator.Tests`.
2. Run `frameshift` against that build output, naming every source file of the production project (here
   the project consists of two files, see [Source files](#source-files)):

   ```bash
   frameshift \
     --test-output tests/Calculator.Tests/bin/Debug/net10.0 \
     --production-dll Calculator.dll \
     --test-dll Calculator.Tests.dll \
     --source src/Calculator/Rates.cs \
     --source src/Calculator/Discounts.cs
   ```

3. Read the per-mutant verdicts and the aggregated mutation score from the console output.

## Usage

The test project must already be built - `frameshift` recompiles only the production source files
it is given, against the test assembly and its dependencies already present in that build output.

### Source files

The whole production assembly is rebuilt from the `--source` files, so pass every file the original
build compiles:

- every `.cs` file of the production project,
- `obj/<configuration>/<tfm>/<Project>.GlobalUsings.g.cs` when implicit usings are enabled,
- but not the generated `*.AssemblyInfo.cs`: `frameshift` adds the `AssemblyVersion` attribute itself,
  so the rebuild fails with a duplicate attribute. Declare attributes the tests depend on, such as
  `InternalsVisibleTo`, in one of your own source files.

The rebuild does not run source generators, defines no conditional compilation symbols and does not
allow unsafe code.

In PowerShell, collect the files like this:

```powershell
$sources = Get-ChildItem src/Calculator -Recurse -Filter *.cs |
    Where-Object FullName -NotMatch '[\\/](bin|obj)[\\/]' |
    ForEach-Object { '--source'; $_.FullName }

frameshift --test-output tests/Calculator.Tests/bin/Debug/net10.0 `
    --production-dll Calculator.dll --test-dll Calculator.Tests.dll @sources `
    --source src/Calculator/obj/Debug/net10.0/Calculator.GlobalUsings.g.cs
```

### Restricting a run to a few files

To mutate only some files, keep every `--source` argument and add `--mutate` for each file to mutate:

```powershell
frameshift --test-output tests/Calculator.Tests/bin/Debug/net10.0 `
    --production-dll Calculator.dll --test-dll Calculator.Tests.dll @sources `
    --mutate src/Calculator/Rates.cs
```

The same assembly is built, so a mutant of a named file is the one a full run produces. The files are
compared by their full path, and a `--mutate` file that is not among the `--source` files ends the run
with a usage error. The mutation score and the reports cover the mutated files only.

### Unsupported test projects

The test assembly has to execute the tests when started with `dotnet exec`. A test project without a runner of its
own, such as an xUnit v2 project (`xunit` with `Microsoft.NET.Test.Sdk`), or an NUnit or MSTest project that runs
only through VSTest, does not: its entry point is an empty one generated by `Microsoft.NET.Test.Sdk`, which exits
with `0` without executing a test. `frameshift` recognises that entry point, stops before the baseline and exits
with `1`. Use xUnit v3, TUnit, or the MSTest or NUnit runner instead.

### Baseline

Before the first mutant, `frameshift` rebuilds the production assembly without any mutation and runs
the test host against it. If that build does not compile, or the test host fails or exceeds
`--timeout-seconds`, the run stops: the compiler errors or the test host output are printed, no score
and no report are produced, and the exit code is `1`.

```text
Usage: frameshift --test-output <dir> --production-dll <file.dll> --test-dll <file.dll> --source <file.cs> [--source <file.cs> ...] [--mutate <file.cs> ...] [--timeout-seconds <seconds>] [--workers <n>] [--max-host-memory-mb <n>] [--test-arg <arg> ...] [--report-format <console|html|markdown|github-summary>] [--report-path <file>]

  --test-output         The build output directory of the test project (contains the test
                           assembly, the production assembly and every dependency of both).
  --production-dll       The file name of the production assembly inside that directory,
                           e.g. MyApp.dll. Recompiled fresh from --source; the copy already in
                           the output directory is never read.
  --test-dll             The file name of the test assembly inside that directory.
                           xUnit v2 and other projects without a runner of their own are rejected.
  --source              A production source file to compile and generate mutations from.
                           Repeatable; pass every source file of the production assembly.
  --mutate              A --source file to generate mutations from. Repeatable. The other
                           --source files are then only compiled. Without it every --source
                           file is mutated.
  --timeout-seconds    The longest one test host run may take before it is killed. The unmutated
                           baseline gets all of it and aborts the run beyond it. A mutant gets
                           10 seconds plus 5 times the baseline duration, never more than this,
                           and is then reported as timed out. Defaults to 60.
  --workers            How many mutants are executed at the same time. Defaults to half the
                           processors, at least 1. Use 1 if the tests share ports, databases or
                           files with fixed paths.
  --max-host-memory-mb The managed heap limit of every test host in MiB, the baseline included.
                           Defaults to 75 % of the total memory divided by --workers, at least
                           2048. 0 sets no limit. A DOTNET_GCHeapHardLimit or
                           DOTNET_GCHeapHardLimitPercent already set is left as it is.
  --test-arg           An argument passed unchanged to every test host. Repeatable. Mutant runs
                           stop at the first failing test without one. A run whose unmutated
                           baseline runs no test ends without a score.
  --report-format      The format of the end-of-run report: 'console', 'html', 'markdown' or
                           'github-summary'. Defaults to 'console'.
  --report-path        The file the end-of-run report is written to. Required for 'html';
                           optional for 'console' and 'markdown', which write to the console when
                           omitted; ignored for 'github-summary', which always appends to the file
                           named by the GITHUB_STEP_SUMMARY environment variable.
```

### A test host that runs no test

The run also stops this way when the baseline passes without having run a test, for example because a
`--test-arg` filter matches nothing or every selected test is skipped. Every mutant would be reported as
`Survived` otherwise. Which runners exit with `0` then (checked with the versions of
[Stopping at the first failure](#stopping-at-the-first-failure), TUnit 1.96.0):

| Runner                                           | Filter matches nothing | Every selected test is skipped    | Detected by                                  |
| ------------------------------------------------ | ---------------------- | --------------------------------- | -------------------------------------------- |
| Testing Platform: TUnit, xUnit v3, MSTest, NUnit | exit code `8`          | exit code `0`, MSTest 3.10.4: `8` | `--minimum-expected-tests 1` on the baseline |
| xUnit v3, native runner                          | exit code `0`          | exit code `0`                     | `-xml <file>` on the baseline                |

`--ignore-exit-code 8` or `TESTINGPLATFORM_EXITCODE_IGNORE` turn exit code `8` of the Testing Platform into `0`;
such a run is detected too. Only the baseline gets these arguments. A runner is recognised by
`Microsoft.Testing.Platform.dll` or `xunit.v3.core.dll` in the test output and by passing with the argument. An
`-xml` of `--test-arg` is used instead of a second one, and `--minimum-expected-tests` of `--test-arg` is left as it
is, so a run that misses it fails the baseline with exit code `9`.

Not detected:

- any other test host, including a hand-written `Main` that runs nothing,
- `--test-arg` values that only list tests, such as `--list-tests` or `-list tests`,
- a Testing Platform run that ignores exit code `9`.

### Switching and rebuilding

Most mutants are compiled together into one assembly, in which the environment variable
`FRAMESHIFT_ACTIVE_MUTANT` selects at most one of them; `frameshift` sets it for every test host and also writes the
mutant into the copy of the assembly that host runs against, so that a child process with a cleared or replaced
environment runs the same mutant. Mutants that cannot be switched without changing their behavior, for example in
constants, expression trees or where `[CallerArgumentExpression]` observes the source text of an argument or
extension receiver, including what `foreach`, a spread or a query hands to the method it finds by name,
those whose own build adds or removes lines and so moves what `[CallerLineNumber]` reports below them,
or where a variable declared in the mutated code stays in scope behind it, are built on their own,
each with a fresh copy of the test output. The output tells how
many mutants took which path; [equivalent mutants](#equivalent-mutants) are not executed and count for neither.

Multi-line string literals, collection expressions, `?.` chains, variables declared inside a lambda or block and
conditional expressions of mutable structs are switched too, except where one of the reasons above applies. In the
switched copy a multi-line string literal is written on one line with the same value, so that no line number
changes. A `u8` literal, a multi-line `$@"..."` string and a format clause with escapes keep their own build.

The run without an active mutant gets the whole `--timeout-seconds`, like the baseline; every mutant gets the
[timeout per mutant](#timeout-per-mutant).

The assembly with all mutants is built with the same optimization level as every other build and first run without an active mutant. If it does
not compile or the test host does not pass with it, a warning is printed and every mutant is built on its own.

Without [a selection of tests](#tests-per-mutant), each mutant runs the whole test suite.

Each mutant still runs in a new test host process, so no static state is carried over. The copy of the test
output is reused, though: each worker keeps one for all the mutants it switches. **A test that leaves files
behind in its output directory, or changes files there, can influence later mutants** and cause false
`Killed` or `Survived` verdicts. Such tests have to clean up after themselves, or use a new temporary
directory.

### Tests per mutant

When the test output contains `Microsoft.Testing.Platform.dll`, `frameshift` finds out which tests reach each
switched mutant and runs only those, when finding that out pays. This is on by default and cannot be turned off.

1. One test host in server mode (`--server`) lists the tests.
2. `frameshift` estimates whether recording pays, see [When nothing is recorded](#when-nothing-is-recorded).
3. Every test then runs once without an active mutant, on its own in a new test host process, so that static
   initializers and lazy caches are recorded for every test that triggers them. This happens once per run and
   costs one test host start per test, shared between the workers.
4. A mutant runs the tests reaching it one at a time, fastest first, in one host, and stops at the first
   failure.

A host is expected to name the tests of a method as the listing host did. When one does not, for example because a
data row contains the current time, every row of that method is recorded and run together, and the output says so.
Such a method is also added to the selection of every mutant that has one, as other data may reach other code.
Finding this out costs one discarded test host start per row of such a method. A mutant host whose names differ for
a method selected row by row leaves the mutant to the full suite.

```text
7 test(s) recorded one at a time; 29 switched mutant(s) run only the tests that reach them, 6 run those first and the full suite unless one fails, 10 run the full suite.
```

For some mutants the tests reaching them may not be all that can kill them, namely when a mutant is reached

- in a static initializer,
- without the test method on the stack: in a fixture, a set up or tear down method, a test class
  constructor, a data source, on the thread pool, on a thread or task of its own, or in a child process,
- in a task, or in an async method or lambda other than the test method, even before its first `await`. Whether
  such code runs on the stack of the test or elsewhere can depend on how busy the machine is,
- in a callback of a `CancellationToken` or run by a `SynchronizationContext`, which may run at once or later,
- more than 1000 times by one test: only that many hits are checked, and each is checked, as a later one may be
  outside the test although the first was not.

A callback that a library or the code itself runs either at once or later, without any of the above, cannot be
recognised. When it runs on the stack of the test while recording, it counts as reached inside the test.

Whether a test waits for such work cannot be told. So the reaching tests run first, and only a failure among them
counts: the mutant is `Killed`. Otherwise, a timeout included, the full suite runs as described above and decides.
Such a mutant runs the full suite straight away when more than half of the tests reach it.

A mutant also runs the full suite straight away when no test on its own reaches it although the full suite does,
and when it is built on its own. It runs the full suite as well when its selected run gives no result, for example
because the host is lost or a test is missing. The timeout of a selected run is derived like the
[timeout per mutant](#timeout-per-mutant), from the time the recording runs of its tests took, host starts
included, and is never longer.

No test is selected, and the output says why, when the test project does not use Microsoft.Testing.Platform, when a
test is not found again in a new test host and its rows cannot be run together, because the host does not name its
method or has none of its rows, when a test does not pass on its own in server mode, when the record is incomplete,
or when `--test-arg` passes anything but `--fail-fast`, `-stopOnFail`, `--stop-on-fail <value>` or
`--maximum-failed-tests <value>`: server mode may ignore test filters.

#### When nothing is recorded

Recording starts one test host per test, which on a large suite with few mutants takes longer than it saves. To
estimate that, two tests per worker, spread over the suite, are recorded first and thrown away. No test is
recorded, and every switched mutant runs the full suite, when

```text
tests x recording host  >  switched mutants x full suite
```

All values are measured in the same run: the recording host is the mean time of the hosts of those sample tests,
and the full suite is the run without an active mutant. The right side is the most a selection can save per
mutant. The number of workers divides both sides alike. The output says when recording is skipped:

```text
Tests are not selected per mutant: recording 1552 test(s) is estimated to take 6208 s, more than the 1008 s it could save across 48 switched mutant(s) (recording host 8.00 s, full suite 42.00 s, 2 worker(s)). Every switched mutant runs the full suite.
```

The numbers in this line are an example. The estimate is rough: it ignores how much workers slow each other down
and that a mutant run stops at the first failure. Because it is made of measured times, two runs of a project
close to the limit can decide differently; the verdicts of both are those of the tests run.

**This assumes tests that do not depend on each other.** A test that only fails because of state another test
left behind, without executing the mutant itself, is not selected, and the mutant is reported as `Survived`.

### Parallel execution

Mutants are executed in parallel, by default on half the processors; `--workers` changes that and
`--workers 1` executes them one after another. Mutants running at the same time never share a copy of
the test output, every mutant has its own test host process, and reports list the mutants in the same order for any number of workers.
Progress is written as mutants finish.

Test suites that share fixed ports, databases or absolute paths can disturb each other and cause false
`Killed` verdicts. Use `--workers 1` for them. Parallel test hosts also compete for the processors: a
test suite that already uses all of them runs slower per mutant and can exceed the timeout per mutant, so
a mutant that would survive is reported as `Timed out`. Lower `--workers` then.

### Timeout per mutant

The baseline runs first and alone. Every mutant then gets
`min(--timeout-seconds, 10 s + 5 x baseline duration)`, where the baseline duration includes compiling the
unmutated sources. The effective value is printed before the first mutant. A fast suite therefore ends an
endless loop after seconds, and `--timeout-seconds` can only lower the value, not raise it above the
derived one.

### Runtime the mutants are compiled against

An assembly compiled against a newer runtime than the one executing it does not load. The tool therefore reads the
target framework of the test project from its `runtimeconfig.json` and compiles the mutants against the installed
`Microsoft.NETCore.App` of that major version, as listed by `dotnet --list-runtimes`. Without that version the
newest patch of the next higher installed major is used, and without any the run fails before the baseline.
Every other shared framework named there, for example `Microsoft.AspNetCore.App`, is referenced the same way. An
assembly in the test output with a higher version than the framework assembly of the same name wins, as in the
test host.

### Memory limit per test host

A mutant that turns a loop into an endless one can allocate until its timeout. Every test host, the baseline
included, therefore runs with a limit on its managed heap, set through `DOTNET_GCHeapHardLimit`. By default this
is 75 % of the total memory (`GC.GetGCMemoryInfo().TotalAvailableMemoryBytes`) divided by `--workers`, and at
least 2 GiB. A host that reaches it gets an `OutOfMemoryException`, normally ends with a failure and the mutant is
`Killed`; the run continues.

`--max-host-memory-mb <n>` sets the limit in MiB, and `--max-host-memory-mb 0` sets none. A
`DOTNET_GCHeapHardLimit` or `DOTNET_GCHeapHardLimitPercent` (also with the `COMPlus_` prefix) that is already set
wins over both. The environment variable also wins over a `System.GC.HeapHardLimit` in the
`runtimeconfig.json` of the test project. A suite that needs more than the limit fails its baseline; raise the
limit then.

What the limit does not do:

- It covers the managed heap only, not native memory.
- It is derived from the total memory, not the free one. A machine already short of memory can still run out, and
  the floor of 2 GiB can be more than a small machine has for every worker.

A test that expects any exception, such as `Assert.Throws<Exception>`, or production code that catches everything,
could swallow the `OutOfMemoryException` and leave the mutant `Survived`. Every host therefore also loads a
[startup hook](https://github.com/dotnet/runtime/blob/main/docs/design/features/host-startup-hook.md) which sees
each `OutOfMemoryException` when it is thrown, before any `catch`. The hook does not measure memory:

- The baseline only notes whether the suite raises one without a mutant. If it does, for example in a test of its
  own error handling, no host is ended for it, a warning says so, and a swallowed one can again leave a mutant
  `Survived`.
- Otherwise every later host ends at the first one with exit code 70, and the mutant is `Killed`. This includes
  one that the code raises itself, or that a single oversized allocation causes far below the limit. A host that
  hangs while ending is `Timed out`.

`--max-host-memory-mb 0` turns the hook off. It is not loaded by processes the tests start, and a test project
that disables startup hooks (`System.StartupHookProvider.IsSupported`) runs without it.

### Test host arguments

Each `--test-arg` value is appended unchanged to `dotnet exec <test.dll>`, in the given order, for the
baseline, the run without an active mutant and every mutant. Some arguments turn
off the [selection of tests](#tests-per-mutant).

### Stopping at the first failure

One failing test is enough to kill a mutant, so every mutant run stops there by default. `frameshift` recognises
the test framework by its assembly in the test output and appends the matching argument after those of
`--test-arg`. The baseline and the run without an active mutant still execute the whole suite.

| Framework (checked version)             | Recognised by                                           | Argument of a mutant run                      |
| --------------------------------------- | ------------------------------------------------------- | --------------------------------------------- |
| TUnit 1.95.10                           | `TUnit.Engine.dll`                                      | `--fail-fast`                                 |
| xUnit v3 4.0.4, Testing Platform runner | `xunit.v3.core.dll`                                     | `--stop-on-fail on`                           |
| xUnit v3 4.0.4, native runner           | `xunit.v3.core.dll`                                     | `-stopOnFail`                                 |
| MSTest 4.5.3, MSTest runner             | `MSTest.TestFramework.dll`                              | `--maximum-failed-tests 1`                    |
| MSTest 3.10.4, MSTest runner            | `Microsoft.VisualStudio.TestPlatform.TestFramework.dll` | `--maximum-failed-tests 1`                    |
| NUnit 5.0.0, NUnit3TestAdapter 6.4.0    | `NUnit3.TestAdapter.dll`                                | `--settings <file>`, which sets `StopOnError` |

Before the first mutant, the test host runs the unmutated assembly once more with that argument. Only if it passes
is the argument used, because a host that does not know it would fail and report every mutant as killed. The
output says which argument is used, or why mutant runs do not stop early:

```text
Mutant runs stop at the first failing test: --fail-fast
```

Nothing is added when `--test-arg` already passes `--fail-fast`, `-stopOnFail`, `--stop-on-fail` or
`--maximum-failed-tests`, and for NUnit when `--settings` or the environment variable
`TESTINGPLATFORM_VSTESTBRIDGE_RUNSETTINGS_FILE` names run settings. To stop early with your own NUnit settings,
set `<StopOnError>true</StopOnError>` in their `<NUnit>` element. There is no switch to turn the default off.

A stopped run exits with a failure and counts as `Killed`. A mutant that fails one test and hangs in a later one
is therefore `Killed`, not `Timed out`. Tests that the framework cancels or never starts do not run their clean
up, which matters if they leave files in the output directory, see
[Switching and rebuilding](#switching-and-rebuilding).

xUnit v2 has no entry: its test assembly is not a test host, see
[Unsupported test projects](#unsupported-test-projects).

### Equivalent mutants

A mutant that provably cannot change behaviour is reported as `Survived` without a test host run, and the
progress line names the reason:

```text
[3/17] Calculator.cs:8 '+ => -' -> Survived (not executed: the mutated expression folds to the same constant)
```

This covers mutants that are syntactically identical to the original, that fold to the same constant outside
of an argument or attribute argument list, a receiver, a `foreach` source, a query, a collection initializer or expression and an interpolation hole, or that sit in an already
unreachable statement. A mutant that adds or removes lines is executed all the same, because it moves what
`[CallerLineNumber]` reports below it. These are the mutants the analyzer reports as
[FSH0002](https://github.com/dailydevops/frameshift/blob/main/docs/rules/FSH0002.md). Those it excludes by
policy ([FSH0008](https://github.com/dailydevops/frameshift/blob/main/docs/rules/FSH0008.md)) can still be
killed, so they are executed. A mutant that does not compile is still reported as `Build failed`. Such a mutant counts into the
score like any other survivor. The one difference to executing it: a slow or flaky test suite can no longer
turn it into `Timed out` or `Killed`.

### Mutants no test executes

Before the first mutant, the test host runs once against the switched assembly without an active mutant. That run
records which mutants it reaches. A switched mutant it never reaches cannot be killed, so it is reported as
`Survived` without a test host run, and the progress line says so:

```text
[4/17] Calculator.cs:12 '- => +' -> Survived (not executed by any test)
```

The end-of-run reports put the same `(not executed by any test)` note behind such a mutant in the list of
survivors: it needs a test that runs the code, not a stronger assertion.

It counts into the score like any other survivor. Every process of that run, child processes included, writes
each mutant it reaches at once into a temporary directory, so a process that is killed loses nothing. Every
mutant is executed when that run records nothing or a record cannot be read completely. Mutants built on their
own are always executed.

This assumes a test suite that executes the same code in every run. A mutant that only some runs reach, for
example through random input or timing, is reported as `Survived` if the recording run did not reach it. A child
process that cannot see the temporary directory, for example in a container, is not recorded.

### Mutants that never change a value

If no test calls it with `a == b`, `a < b` and `a <= b` always give the same result, so no test can tell them
apart. The run without an active mutant therefore also evaluates the value of such a mutant next to the
original's. A switched mutant it reaches, but whose value never differs, is reported as `Survived` without a test
host run of its own:

```text
[1/4] Calculator.cs:12 '< => <=' -> Survived (never changed a value)
```

It counts into the score like any other survivor. Only mutants of expressions whose second evaluation cannot be
observed are compared: built from literals, locals, value parameters, built-in operators, numeric conversions and
`?:`, all of type `bool`, `char`, an integer type, `float` or `double`. Calls, members such as properties, fields
and constants, assignments, `await`, `ref`, `in` and `out` variables, checked operations and integral division
(by `/` or `%`), which can throw, are not eligible, neither in the original nor in the mutant. Every other mutant
is executed. `float` and `double` values are compared bit by bit.

The limitations of [Mutants no test executes](#mutants-no-test-executes) apply here too: the test suite has to
pass the same values in every run, and a local or parameter must not be changed by another thread while the
expression is evaluated.

### Identical mutants

For `c ? a : b`, swapping the branches, negating the condition and, for a condition `!x`, removing the negation
are the same program. Only one of them is executed. The others are reported with their own location and operator
and the copied verdict, which counts into the score as usual:

```text
[2/9] Calculator.cs:5 'c ? a : b => !c ? a : b' -> Killed (same program as 'c ? a : b => c ? b : a', not executed again)
```

This applies only if `c`, or `x`, is of type `bool`. It does not apply inside expression trees and query
expressions, to conditionals whose source text a `[CallerArgumentExpression]` parameter can receive, inside
collection expressions and interpolated string handlers. Neither does it apply to swapping the branches of a
multi-line conditional, which moves the lines `[CallerLineNumber]` reports, or to a mutant that adds or removes
lines. All such mutants are executed. Comparison and equality operators are never
grouped.

### Timings

Every completed run ends its progress output with the baseline duration, the total duration, the mutants
executed per second and the time spent compiling mutants, preparing the copies of the test output
(including their removal) and running the test host. The mutants per second include building and checking
the assembly with all mutants, and recording the [tests per mutant](#tests-per-mutant). The three phase times are accumulated over all
mutants, without the baseline, so they can exceed the wall-clock time once runs overlap. Timings are not
part of the reports.

### Report Formats

By default, the end-of-run report is plain text appended to the console output. Three other
formats are available via `--report-format`:

- `html` - a single self-contained HTML document (no external stylesheets or scripts), written to
  the file named by `--report-path`. Suitable for double-clicking open from a file explorer.
- `markdown` - GitHub-flavored Markdown, written to `--report-path` if given, or to the console
  otherwise. Suitable for pasting into a pull request comment.
- `github-summary` - the same Markdown as `markdown`, but appended straight to the file named by
  the `GITHUB_STEP_SUMMARY` environment variable, so the report shows up as the GitHub Actions
  job's own summary. Only usable inside an Actions job; `--report-path` is ignored for this format.

```bash
frameshift \
  --test-output tests/Calculator.Tests/bin/Debug/net10.0 \
  --production-dll Calculator.dll \
  --test-dll Calculator.Tests.dll \
  --source src/Calculator/Rates.cs \
  --source src/Calculator/Discounts.cs \
  --report-format html \
  --report-path mutation-report.html
```

### Basic Example

Run after `dotnet build` has produced `bin/Debug/net10.0` for the test project:

```bash
frameshift \
  --test-output tests/Calculator.Tests/bin/Debug/net10.0 \
  --production-dll Calculator.dll \
  --test-dll Calculator.Tests.dll \
  --source src/Calculator/Rates.cs \
  --source src/Calculator/Discounts.cs
```

### Advanced Example

Capping the timeout of a slow test suite:

```bash
frameshift \
  --test-output tests/Calculator.Tests/bin/Debug/net10.0 \
  --production-dll Calculator.dll \
  --test-dll Calculator.Tests.dll \
  --source src/Calculator/Rates.cs \
  --source src/Calculator/Discounts.cs \
  --timeout-seconds 30
```

### Exit codes

The exit code answers "did the run complete", not "did the code pass mutation testing":

| Code  | Meaning                                                                                                              |
| ----- | -------------------------------------------------------------------------------------------------------------------- |
| `0`   | A score was produced, whatever it is.                                                                                |
| `1`   | The test assembly cannot execute tests, or the unmutated baseline did not compile, failed, timed out or ran no test. |
| `2`   | The invocation itself was wrong.                                                                                     |
| `130` | The run was interrupted.                                                                                             |

Gating a build on a minimum mutation score is a policy decision this tool
deliberately does not make on a caller's behalf.

## Requirements

- .NET 10.0 or higher - the tool itself targets `net10.0`.
- A test project that is a test host of its own (see [Unsupported test projects](#unsupported-test-projects)),
  already built with `dotnet build`, whose output directory contains the test
  assembly, the production assembly, and every dependency of both.

## Related Packages

- [**NetEvolve.FrameShift**](https://www.nuget.org/packages/NetEvolve.FrameShift/) - the Roslyn
  analyzer that reports mutation-testing gaps at build time, without executing a single test.

## Documentation

For complete documentation, please visit the [official documentation](https://github.com/dailydevops/frameshift/blob/main/README.md).

## Contributing

Contributions are welcome! Please read the [Contributing Guidelines](https://github.com/dailydevops/frameshift/blob/main/CONTRIBUTING.md) before submitting a pull request.

## Support

- **Issues**: Report bugs or request features on [GitHub Issues](https://github.com/dailydevops/frameshift/issues)
- **Documentation**: Read the full documentation at [https://github.com/dailydevops/frameshift](https://github.com/dailydevops/frameshift)

## License

This project is licensed under the MIT License - see the [LICENSE](https://github.com/dailydevops/frameshift/blob/main/LICENSE) file for details.

---

> [!NOTE]
> **Made with ❤️ by the NetEvolve Team**
> Visit us at [https://www.daily-devops.net](https://www.daily-devops.net) for more information about our services and solutions.
