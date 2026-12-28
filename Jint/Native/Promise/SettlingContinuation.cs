using System.Runtime.ExceptionServices;
using Jint.Native.Iterator;
using Jint.Runtime;

namespace Jint.Native.Promise;

/// <summary>
/// The steps of a built-in that awaits, and that has to settle a promise which is not the result capability of the
/// reaction: the closure of <see href="https://tc39.es/ecma262/#sec-array.fromasync">Array.fromAsync</see>, for example. An
/// exception that ends the steps rejects that promise, because nothing else would.
/// </summary>
/// <remarks>
/// For the specification these steps are an async function, whose abrupt completion always rejects its promise. An exception
/// that is no throw completion also goes on to the host, see <see cref="PromiseOperations.InterruptedBy"/>. The steps run in
/// the realm that was running when they were registered.
/// </remarks>
/// <param name="steps">What to do when the awaited promise has settled.</param>
/// <param name="realm">The realm to run them in.</param>
/// <param name="reject">Rejects the promise. It must not run script, because an exception may be on its way to the host.</param>
internal sealed class SettlingContinuation(IPromiseContinuation steps, Realm realm, Action<JsValue> reject) : IPromiseContinuation
{
    public void Invoke(Engine engine, JsValue value, ReactionType type)
    {
        using var scope = new RealmScope(engine, realm);
        Exception failure;
        try
        {
            steps.Invoke(engine, value, type);
            return;
        }
        catch (Exception e)
        {
            failure = e;
        }

        // Only now, and not in the handler: until it ends, the stack still holds all frames down to where the exception was
        // raised, and the last of them may have been the last that fitted.
        if (IteratorInstance.TryGetError(engine, realm, failure, out var error))
        {
            reject(error);
            return;
        }

        reject(PromiseOperations.InterruptedBy(failure, realm));
        ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
