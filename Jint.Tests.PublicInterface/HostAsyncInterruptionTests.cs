#nullable enable

using System.Collections;
using Jint.Native;
using Jint.Runtime;

namespace Jint.Tests.PublicInterface;

/// <summary>
/// What waits for a promise after an exception that script cannot catch, a limit or one of a host function, has ended the
/// job that had to settle it. The host gets the exception, and the promise is rejected with an error that
/// <see cref="JintException.TryGetClrException"/> maps to it, as after a <c>throw</c>.
/// </summary>
/// <remarks>
/// Such a promise used to stay pending for ever, so whoever waited for it waited for <c>PromiseTimeout</c>. Nothing here
/// waits for anything but jobs.
/// </remarks>
public class HostAsyncInterruptionTests
{
    private const string AsyncFunction = "The async function was interrupted.";
    private const string AsyncGenerator = "The async generator was interrupted.";
    private const string PromiseJob = "The promise job was interrupted.";
    private const string Disposal = "The disposal was interrupted.";

    private const string Numbers = "async function* numbers() { yield 1; yield 2; }";

    private const string StopsInDone = """
        var source = {
            __proto__: AsyncIterator.prototype,
            next() { return { get done() { stop(); return true; } }; },
        };
        """;

    private const string StopsInTheSecondStep = """
        var source = {
            __proto__: AsyncIterator.prototype,
            steps: 0,
            next() { if (++this.steps === 2) stop(); return { value: 1, done: this.steps >= 2 }; },
        };
        """;

    /// <summary>
    /// A script with a function <c>work</c>. It returns a promise, and a job that has to settle this promise, or one that it
    /// waits for, runs <c>stop()</c>.
    /// </summary>
    public sealed record Shape(string Name, string Message, string Script)
    {
        public override string ToString() => Name;
    }

    private static readonly Shape[] _shapes =
    [
        new("async function", AsyncFunction, "async function work() { await null; stop(); }"),
        new("async arrow function", AsyncFunction, "var work = async () => (await null, stop());"),
        new("async method that awaits another", AsyncFunction, """
            var o = { async inner() { await null; stop(); }, async outer() { await this.inner(); } };
            var work = () => o.outer();
            """),
        new("await of a promise whose constructor stops", AsyncFunction, "async function work() { await null; await stopsWhenAwaited(); }"),
        new("for await", AsyncFunction, "async function work() { for await (const x of [Promise.resolve(1)]) stop(); }"),
        new("for await over a generator", AsyncGenerator, """
            async function* numbers() { yield 1; await null; stop(); }
            async function work() { for await (const x of numbers()) { } }
            """),
        new("using", AsyncFunction, "async function work() { await null; using r = { [Symbol.dispose]() { stop(); } }; }"),
        new("using after a throw", AsyncFunction, """
            async function work() {
                await null;
                using r = { [Symbol.dispose]() { stop(); } };
                if (!state.passes) throw new Error('of script');
            }
            """),
        new("await using without another await", AsyncFunction, """
            async function work() {
                await using r = { [Symbol.asyncDispose]() { return stopsWhenAwaited(); } }, first = { async [Symbol.asyncDispose]() { } };
            }
            """),
        new("await using without another await after a throw", AsyncFunction, """
            async function work() {
                await using r = { [Symbol.asyncDispose]() { return stopsWhenAwaited(); } }, first = { async [Symbol.asyncDispose]() { } };
                if (!state.passes) throw new Error('of script');
            }
            """),
        new("await using after an await", AsyncFunction, """
            async function work() {
                await null;
                await using r = { [Symbol.asyncDispose]() { return stopsWhenAwaited(); } }, first = { async [Symbol.asyncDispose]() { } };
            }
            """),
        new("next of a generator", AsyncGenerator, "var work = () => (async function* () { await null; stop(); })().next();"),
        new("next of a generator that disposes", AsyncGenerator, """
            var work = () => (async function* () {
                await using r = { [Symbol.asyncDispose]() { return stopsWhenAwaited(); } }, first = { async [Symbol.asyncDispose]() { } };
            })().next();
            """),
        new("next of a generator that disposes after a throw", AsyncGenerator, """
            var work = () => (async function* () {
                await using r = { [Symbol.asyncDispose]() { return stopsWhenAwaited(); } }, first = { async [Symbol.asyncDispose]() { } };
                if (!state.passes) throw new Error('of script');
            })().next();
            """),
        new("next of a generator that delegates", AsyncGenerator, """
            var inner = { [Symbol.asyncIterator]() { return this; }, async next() { return { get done() { stop(); return true; } }; } };
            var work = () => (async function* () { yield* inner; })().next();
            """),
        new("return of a generator at a yield", AsyncGenerator, """
            function work() { const g = (async function* () { yield 1; })(); g.next(); return g.return(stopsWhenAwaited()); }
            """),
        new("return of a generator that has ended", AsyncGenerator, """
            function work() { const g = (async function* () { await null; })(); g.next(); return g.return(stopsWhenAwaited()); }
            """),
        new("return of a generator that delegates", AsyncGenerator, """
            var inner = {
                [Symbol.asyncIterator]() { return this; },
                async next() { return { value: 1, done: false }; },
                async return() { return { get done() { stop(); return true; } }; },
            };
            function work() { const g = (async function* () { yield* inner; })(); g.next(); return g.return(7); }
            """),
        new("then", PromiseJob, "var work = () => Promise.resolve().then(stop);"),
        new("catch", PromiseJob, "var work = () => Promise.reject(1).catch(stop);"),
        new("finally", PromiseJob, "var work = () => Promise.resolve().finally(stop);"),
        new("then of a subclass", PromiseJob, "class Mine extends Promise { } var work = () => Mine.resolve().then(stop);"),
        new("thenable", PromiseJob, "var work = () => Promise.resolve({ then(resolve) { stop(); resolve(1); } });"),
        new("then getter of a result", PromiseJob, "var work = () => Promise.resolve().then(() => ({ get then() { stop(); } }));"),
        new("then getter of the result of an async function", PromiseJob, "async function work() { await null; return { get then() { stop(); } }; }"),
        new("Promise.all", PromiseJob, "var work = () => Promise.all([1, Promise.resolve().then(stop)]);"),
        new("AsyncDisposableStack", Disposal, """
            function work() {
                const stack = new AsyncDisposableStack();
                stack.defer(stopsWhenAwaited);
                stack.defer(async () => { });
                return stack.disposeAsync();
            }
            """),
        new("Array.fromAsync", PromiseJob, "var work = () => Array.fromAsync([1], stop);"),
        new("Array.fromAsync that awaits what the mapper answered", PromiseJob, "var work = () => Array.fromAsync([1], stopsWhenAwaited);"),
        new("Array.fromAsync of an async iterator", PromiseJob, $"{StopsInDone} var work = () => Array.fromAsync(source);"),
        new("Array.fromAsync of an async iterator that stops later", PromiseJob, $"{StopsInTheSecondStep} var work = () => Array.fromAsync(source);"),
        new("Array.fromAsync of an array-like", PromiseJob, "var work = () => Array.fromAsync({ length: 1, 0: 1 }, stop);"),
        new("Array.fromAsync of an array-like that stops later", PromiseJob, "var work = () => Array.fromAsync({ length: 2, 0: 1, get 1() { stop(); } });"),
        new("next of a map helper", PromiseJob, $"{Numbers} var work = () => numbers().map(stop).next();"),
        new("next of a map helper that awaits what the mapper answered", PromiseJob, $"{Numbers} var work = () => numbers().map(stopsWhenAwaited).next();"),
        new("next of a filter helper", PromiseJob, $"{Numbers} var work = () => numbers().filter(stop).next();"),
        new("next of a filter helper that takes another step", PromiseJob, $"{StopsInTheSecondStep} var work = () => source.filter(() => false).next();"),
        new("next of a take helper", PromiseJob, $"{StopsInDone} var work = () => source.take(1).next();"),
        new("next of a drop helper", PromiseJob, $"{StopsInTheSecondStep} var work = () => source.drop(1).next();"),
        new("next of a flatMap helper", PromiseJob, $"{Numbers} var work = () => numbers().flatMap(x => {{ stop(); return [x]; }}).next();"),
        new("next of a flatMap helper with an inner iterator", PromiseJob, $"{Numbers} {StopsInTheSecondStep} var work = () => numbers().flatMap(() => source.drop(1)).next();"),
        new("return of a flatMap helper", PromiseJob, """
            var source = {
                __proto__: AsyncIterator.prototype,
                next() { return { value: 1, done: false }; },
                return() { stop(); return { }; },
            };
            function work() { const helper = source.flatMap(() => [1, 2]); return helper.next().then(() => helper.return()); }
            """),
        new("reduce", PromiseJob, $"{Numbers} var work = () => numbers().reduce(stop);"),
        new("toArray", PromiseJob, $"{StopsInTheSecondStep} var work = () => source.toArray();"),
        new("forEach", PromiseJob, $"{Numbers} var work = () => numbers().forEach(stop);"),
        new("forEach that awaits what the callback answered", PromiseJob, $"{Numbers} var work = () => numbers().forEach(stopsWhenAwaited);"),
        new("some", PromiseJob, $"{Numbers} var work = () => numbers().some(stop);"),
        new("every", PromiseJob, $"{Numbers} var work = () => numbers().every(stop);"),
        new("find", PromiseJob, $"{Numbers} var work = () => numbers().find(stop);"),
        new("find that closes its source", PromiseJob, """
            var source = {
                __proto__: AsyncIterator.prototype,
                next() { return { value: 1, done: false }; },
                return() { stop(); return { }; },
            };
            var work = () => source.find(() => true);
            """),
    ];

    private static Shape ShapeOf(string name) => _shapes.Single(x => x.Name == name);

    private static Engine CreateEngine(Shape shape, Interruption interruption = Interruption.HostException, Action<Options>? configure = null)
    {
        var engine = InterruptibleEngine.Create(interruption, configure);
        engine.Execute(shape.Script);
        return engine;
    }

    private static Exception? Run(Engine engine, string script) => Caught.Exception(() => engine.Execute(script));

    /// <summary>Asks for the outcome of <c>state.promise</c> in a call of its own, and not in a way that could wait.</summary>
    private static Exception? FailureOfThePromise(Engine engine)
    {
        engine.Execute("state.outcome = 'pending'; state.promise.then(() => { state.outcome = 'fulfilled'; }, e => { state.outcome = 'rejected'; state.error = e; });");
        engine.Evaluate("state.outcome").AsString().Should().Be("rejected");
        return Run(engine, "throw state.error;");
    }

    /// <summary>An error with <paramref name="message"/> that stands for <paramref name="original"/>.</summary>
    private static void ShouldStandFor(Exception? failure, Exception? original, string message)
    {
        failure.Should().BeOfType<JavaScriptException>().Which.Message.Should().Be(message);
        JintException.TryGetClrException(failure, out var clrException).Should().BeTrue();
        clrException.Should().BeSameAs(original);
    }

    [Test]
    public void ALaterCallGetsTheError([Values] Interruption interruption, [ValueSource(nameof(_shapes))] Shape shape)
    {
        var engine = CreateEngine(shape, interruption);

        var failure = Run(engine, "state.promise = work();");
        failure.ShouldBeTheInterruption(interruption);

        ShouldStandFor(FailureOfThePromise(engine), failure, shape.Message);
    }

    /// <summary>The scripts of this fixture have no other fault than the interruption.</summary>
    [Test]
    public void ThePromiseIsFulfilledWithoutAnInterruption([ValueSource(nameof(_shapes))] Shape shape)
    {
        var engine = CreateEngine(shape);
        engine.Execute("state.passes = true;");

        Run(engine, "work().then(() => { state.outcome = 'fulfilled'; });").Should().BeNull();

        engine.Evaluate("state.outcome").AsString().Should().Be("fulfilled");
    }

    /// <summary>
    /// The module waited when the exception came, so it is the next call in which it fails. It has failed because of the
    /// interruption, so a restore gives it a new start.
    /// </summary>
    [Test]
    public void AModuleThatWaitsForItFails([Values] Interruption interruption, [ValueSource(nameof(_shapes))] Shape shape)
    {
        var engine = CreateEngine(shape, interruption);
        engine.Modules.Add("waits", "await work(); export const v = 1;");
        engine.Modules.Add("needsIt", "import { v } from 'waits'; export const w = v + 1;");
        var snapshot = engine.Advanced.CaptureGlobalSnapshot();

        var failure = Caught.Exception(() => engine.Modules.Import("needsIt"));
        failure.ShouldBeTheInterruption(interruption);

        ShouldStandFor(Caught.Exception(() => engine.Modules.Import("waits")), failure, shape.Message);
        ShouldStandFor(Caught.Exception(() => engine.Modules.Import("needsIt")), failure, shape.Message);

        engine.Advanced.RestoreGlobalSnapshot(snapshot);
        engine.Execute("state.passes = true;");
        engine.Modules.Import("needsIt").Get("w").AsNumber().Should().Be(2);
    }

    /// <summary>
    /// The host gets the exception, so it does not hear of the same failure as a rejection that nothing handled, whichever
    /// promise it passes on to. For a promise that fails with the error later, no exception tells the host.
    /// </summary>
    [Test]
    public void OnlyALaterPromiseIsReportedAsAnUnhandledRejection([ValueSource(nameof(_shapes))] Shape shape)
    {
        var engine = CreateEngine(shape);
        var reports = new List<string>();
        engine.Tasks.PromiseRejectionTracker += (_, args) => reports.Add($"{args.Operation} {args.Value}");

        Run(engine, """
            state.promise = work();
            state.derived = state.promise.then(() => 1);
            (async () => { await state.promise; })();
            """).ShouldBeTheInterruption(Interruption.HostException);
        engine.Execute("0");
        reports.RemoveAll(static x => x is "Reject 1" or "Handle 1");
        reports.Should().BeEmpty("the host has got the exception");

        engine.Execute("state.promise.catch(e => { state.error = e; });");
        reports.Should().BeEmpty("nothing was reported that could be handled now");

        engine.Execute("state.promise.then(() => 1);");
        engine.Execute("Promise.reject(state.error);");
        reports.Should().Equal($"Reject Error: {shape.Message}", $"Reject Error: {shape.Message}");
    }

    /// <summary>The exception ends the call. Script that waits can go on only in the next one, as any job that is left does.</summary>
    [Test]
    public void ScriptHearsOfItInTheNextCall([Values] Interruption interruption)
    {
        var engine = InterruptibleEngine.Create(interruption);
        engine.Execute("""
            state.log = '';
            async function inner() {
                try { await null; stop(); } catch { state.log += 'inner caught;'; } finally { state.log += 'inner finally;'; }
            }
            async function outer() {
                try { await inner(); } catch (e) { state.log += `outer caught ${e.message};`; }
                await null;
                state.log += 'outer went on;';
            }
            """);

        Run(engine, "outer();").ShouldBeTheInterruption(interruption);

        engine.Evaluate("state.log").AsString().Should().BeEmpty();
        engine.Evaluate("state.log").AsString().Should().Be($"outer caught {AsyncFunction};outer went on;");
    }

    [Test]
    public void TheErrorNamesTheHostsFailureOnlyWhenTheHostAllowsIt([ValueSource(nameof(_shapes))] Shape shape)
    {
        var engine = CreateEngine(shape, configure: static options => options.Interop.ExposeDetailedExceptionMessages = true);

        var failure = Run(engine, "state.promise = work();");

        ShouldStandFor(FailureOfThePromise(engine), failure, $"{shape.Message} secret of the host");
    }

    /// <summary>A host that keeps the promise and unwraps it in a later call does not wait for <c>PromiseTimeout</c>.</summary>
    [Test]
    public async Task AHostThatUnwrapsThePromiseLaterGetsTheError([ValueSource(nameof(_shapes))] Shape shape)
    {
        var engine = CreateEngine(shape, configure: static options => options.Constraints.PromiseTimeout = TimeSpan.FromSeconds(2));
        var failure = Run(engine, "state.promise = work();");
        var promise = engine.Evaluate("state.promise");

        var later = Caught.Exception(() => promise.UnwrapIfPromise());
        later.Should().BeOfType<PromiseRejectedException>();
        JintException.TryGetClrException(later, out var clrException).Should().BeTrue();
        clrException.Should().BeSameAs(failure);

        later = await Caught.ExceptionAsync(() => engine.EvaluateAsync("state.promise"));
        later.Should().BeOfType<PromiseRejectedException>();
        JintException.TryGetClrException(later, out clrException).Should().BeTrue();
        clrException.Should().BeSameAs(failure);
    }

    /// <summary>The task of the call that is interrupted fails with the exception itself, not with the error of the promise.</summary>
    [Test]
    public async Task TheTaskOfTheInterruptedCallFailsWithTheException([Values] Interruption interruption, [ValueSource(nameof(_shapes))] Shape shape)
    {
        var engine = CreateEngine(shape, interruption);

        var failure = await Caught.ExceptionAsync(() => engine.EvaluateAsync("state.promise = work()"));

        failure.ShouldBeTheInterruption(interruption);
        ShouldStandFor(FailureOfThePromise(engine), failure, shape.Message);
    }

    [Test]
    public async Task ACancelledCallRejectsThePromiseToo()
    {
        var engine = CreateEngine(ShapeOf("async function"));
        using var cancellation = new CancellationTokenSource();
        engine.SetValue("interrupt", new Action(cancellation.Cancel));

        var failure = await Caught.ExceptionAsync(() => engine.EvaluateAsync("state.promise = work()", cancellationToken: cancellation.Token));

        failure.Should().BeAssignableTo<OperationCanceledException>();
        FailureOfThePromise(engine).Should().BeOfType<JavaScriptException>().Which.Message.Should().Be(AsyncFunction);
    }

    /// <summary>This limit drops all jobs that are left, but the promise is settled by then.</summary>
    [TestCase("(async () => { await null; fill(); })()", AsyncFunction)]
    [TestCase("Array.fromAsync([1], fill)", PromiseJob)]
    [TestCase("Array.fromAsync({ length: 1 }, fill)", PromiseJob)]
    [TestCase("numbers().map(fill).next()", PromiseJob)]
    [TestCase("numbers().flatMap(fill).next()", PromiseJob)]
    [TestCase("numbers().forEach(fill)", PromiseJob)]
    public void AMemoryLimitRejectsThePromiseToo(string work, string message)
    {
        var engine = new Engine(static options => options.LimitMemory(16_000_000));
        engine.Execute($$"""
            var state = { };
            {{Numbers}}
            function fill() { const kept = []; for (;;) { kept.push(new Array(1000).fill(kept.length)); } }
            """);

        var failure = Run(engine, $"state.promise = {work};");
        failure.Should().BeOfType<MemoryLimitExceededException>();

        ShouldStandFor(FailureOfThePromise(engine), failure, message);
    }

    /// <summary>The limit is met in a job of <c>toArray</c>, which closes its source before the exception goes on.</summary>
    [Test]
    public void ALimitOfTheArraySizeRejectsThePromiseToo()
    {
        var engine = new Engine(static options => options.Constraints.MaxArraySize = 1);
        engine.Execute($"var state = {{ }}; {Numbers}");

        var failure = Run(engine, "state.promise = numbers().toArray();");
        failure.Should().BeOfType<MemoryLimitExceededException>();

        ShouldStandFor(FailureOfThePromise(engine), failure, PromiseJob);
    }

    /// <summary>
    /// A helper has ended, as after a <c>throw</c>, and does not say that it still runs. Its source is left open, because no
    /// script may run while the exception is on its way.
    /// </summary>
    [Test]
    public void AnInterruptedHelperHasEnded(
        [Values] Interruption interruption,
        [Values(
            "from(() => ({ value: 1 })).map(stop)",
            "from(() => ({ value: 1 })).filter(stop)",
            "from(() => ({ value: 1 })).flatMap(stop)",
            "from(() => ({ get done() { stop(); } })).take(1)",
            "from(() => ({ get done() { stop(); } })).drop(1)",
            "from(stop).map(x => x)")] string helper)
    {
        var engine = InterruptibleEngine.Create(interruption);
        engine.Execute($$"""
            state.log = [];
            var from = next => ({ __proto__: AsyncIterator.prototype, next, return() { state.log.push('closed'); return { }; } });
            var helper = {{helper}};
            """);

        Run(engine, "helper.next();").ShouldBeTheInterruption(interruption);
        engine.Execute("helper.next().then(r => { state.log.push(r.value, r.done); }, e => { state.log.push(e.message); });");
        engine.Execute("helper.return().then(r => { state.log.push(r.value, r.done); }, e => { state.log.push(e.message); });");

        engine.Evaluate("state.log.join()").AsString().Should().Be(",true,,true");
    }

    /// <summary>
    /// The source of a helper can be a helper, and so on, so an exception from the innermost one passes as many levels as
    /// script likes. It must not be thrown again from inside a handler at each of them: the stack keeps the frames below
    /// until the handler ends, and the process ends with a stack overflow.
    /// </summary>
    [Test]
    public void AnInterruptionPassesDeeplyNestedHelpers(
        [Values] Interruption interruption,
        [Values("inner.map(x => x)", "source(() => ({ value: 1 })).flatMap(() => inner)")] string level,
        [Values("next", "return")] string method)
    {
        DedicatedThread.Run(() =>
        {
            var engine = InterruptibleEngine.Create(interruption);
            engine.Execute($$"""
                state.passes = true;
                var source = next => ({ __proto__: AsyncIterator.prototype, next, return: stop });
                var helper = source(() => { stop(); return { value: 1 }; });
                for (let i = 0; i < 150; i++) { const inner = helper; helper = {{level}}; }
                """);

            // From here every level of flatMap has its inner iterator.
            engine.Execute("helper.next();");
            engine.Execute("state.passes = false;");

            Run(engine, $"helper.{method}();").ShouldBeTheInterruption(interruption);

            engine.Execute("helper.next().then(r => { state.done = r.done; });");
            engine.Evaluate("state.done").AsBoolean().Should().BeTrue();
        }, maxStackSize: 1024 * 1024);
    }

    /// <summary>
    /// With <c>CatchClrExceptions</c> an exception of the host is one that script can catch, so it ends nothing but the
    /// promise.
    /// </summary>
    [TestCase("Array.fromAsync(numbers)")]
    [TestCase("AsyncIterator.from(numbers).toArray()")]
    [TestCase("AsyncIterator.from(numbers).drop(1).next()")]
    public void AnExceptionThatScriptMayCatchOnlyRejectsThePromise(string work)
    {
        var engine = new Engine(static options => options.CatchClrExceptions());
        engine.SetValue("numbers", new FailsToGoOn());

        engine.Execute($"var state = {{ }}; state.promise = {work};");

        FailureOfThePromise(engine).Should().BeOfType<JavaScriptException>().Which.Message.Should().NotBe(PromiseJob);
    }

    private sealed class FailsToGoOn : IEnumerable<int>
    {
        public IEnumerator<int> GetEnumerator()
        {
            yield return 1;
            throw new InvalidOperationException("secret of the host");
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>The generator has ended, as after a <c>throw</c>, and does not keep later requests waiting.</summary>
    [Test]
    public void AnInterruptedGeneratorHasEnded(
        [Values] Interruption interruption,
        [Values("stop();", "await null; stop();", "yield* inner;", "{ using r = { [Symbol.dispose]() { stop(); } }; }")] string body)
    {
        var engine = InterruptibleEngine.Create(interruption);
        engine.Execute($$"""
            var inner = { [Symbol.asyncIterator]() { return this; }, async next() { return { get done() { stop(); return true; } }; } };
            var g = (async function* () { {{body}} yield 1; })();
            state.log = [];
            """);

        Run(engine, "g.next();").ShouldBeTheInterruption(interruption);
        engine.Execute("g.next().then(r => { state.log.push(r.value, r.done); });");
        engine.Execute("g.return(7).then(r => { state.log.push(r.value, r.done); });");
        engine.Execute("g.throw(8).catch(e => { state.log.push(e); });");

        engine.Evaluate("state.log.join()").AsString().Should().Be(",true,7,true,8");
    }

    /// <summary>Requests that were queued behind the interrupted one are answered by jobs of the next call.</summary>
    [Test]
    public void TheQueuedRequestsOfAnInterruptedGeneratorAreAnswered(
        [Values] Interruption interruption,
        [Values("await null; stop();", "yield* inner;", "await null; using r = { [Symbol.dispose]() { stop(); } }; return;")] string body)
    {
        var engine = InterruptibleEngine.Create(interruption);
        engine.Execute($$"""
            var inner = { [Symbol.asyncIterator]() { return this; }, async next() { return { get done() { stop(); return true; } }; } };
            var g = (async function* () { {{body}} yield 1; })();
            state.log = [];
            var note = p => { p.then(r => { state.log.push(r.value, r.done); }, e => { state.log.push(e.message ?? e); }); };
            """);

        Run(engine, "note(g.next()); note(g.next()); note(g.return(7)); note(g.throw(8)); note(g.next());").ShouldBeTheInterruption(interruption);
        engine.Execute("0");

        engine.Evaluate("state.log.join()").AsString().Should().Be($"{AsyncGenerator},,true,7,true,8,,true");
    }

    /// <summary>
    /// The value of a request is an ordinary object, so a <c>then</c> on <c>Object.prototype</c> can interrupt its promise
    /// alone. The generator itself is not at fault and goes on.
    /// </summary>
    [Test]
    public void AGeneratorGoesOnWhenOnlyTheAnswerWasInterrupted([Values] Interruption interruption)
    {
        var engine = InterruptibleEngine.Create(interruption);
        engine.Execute("""
            var g = (async function* () { yield 1; yield 2; yield 3; })();
            state.log = [];
            Object.defineProperty(Object.prototype, 'then', { configurable: true, get() { if (this.value === 1) stop(); } });
            """);

        Run(engine, "state.promise = g.next(); g.next().then(r => { state.log.push(r.value); });").ShouldBeTheInterruption(interruption);
        engine.Execute("g.next().then(r => { state.log.push(r.value); });");

        engine.Evaluate("state.log.join()").AsString().Should().Be("2,3");
        FailureOfThePromise(engine).Should().BeOfType<JavaScriptException>().Which.Message.Should().Be(PromiseJob);
    }

    /// <summary>
    /// A generator that delegates to an object of the host disposes of its enumerator when it is closed.
    /// </summary>
    [Test]
    public void AnEnumeratorOfTheHostThatFailsToDisposeInterruptsTheGenerator([Values("return", "throw")] string request)
    {
        var engine = InterruptibleEngine.Create(Interruption.HostException);
        engine.SetValue("numbers", new FailsToDispose());
        engine.Execute("var g = (async function* () { yield* numbers; })(); g.next();");

        var failure = Run(engine, $"state.promise = g.{request}(7);");
        failure.ShouldBeTheInterruption(Interruption.HostException);

        // A `throw` closes the enumerator at once, so the exception leaves the call and nobody has its promise.
        if (request == "return")
        {
            ShouldStandFor(FailureOfThePromise(engine), failure, AsyncGenerator);
        }

        engine.Execute("g.next().then(r => { state.done = r.done; });");
        engine.Evaluate("state.done").Should().Be(JsBoolean.True);
    }

    private sealed class FailsToDispose : IEnumerable<int>
    {
        public IEnumerator<int> GetEnumerator()
        {
            try
            {
                yield return 1;
                yield return 2;
            }
            finally
            {
                throw new InvalidOperationException("secret of the host");
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>The hooks take another path through the job of a thenable, and each <c>Enter</c> still needs its <c>Exit</c>.</summary>
    [Test]
    public void TheHooksOfAJobAreLeft([ValueSource(nameof(_shapes))] Shape shape)
    {
        var hooks = new CountingHooks();
        var engine = CreateEngine(shape, configure: options => options.Host.JobCallbacks = hooks);

        var failure = Run(engine, "state.promise = work();");
        failure.ShouldBeTheInterruption(Interruption.HostException);
        hooks.Depth.Should().Be(0);

        ShouldStandFor(FailureOfThePromise(engine), failure, shape.Message);
        hooks.Depth.Should().Be(0);
    }

    private sealed class CountingHooks : JobCallbackHooks
    {
        private static readonly object _context = new();

        internal int Depth { get; private set; }

        protected override object? Capture(Engine engine) => _context;

        protected override object? Enter(Engine engine, object hostDefined)
        {
            Depth++;
            return null;
        }

        protected override void Exit(Engine engine, object? token) => Depth--;
    }
}
