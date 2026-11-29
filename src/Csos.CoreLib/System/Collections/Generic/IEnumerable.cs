namespace System.Collections.Generic;

// TODO: .NET's are covariant (IEnumerable<out T>), but csosc's casts and interface calls don't
// know variance yet, so these aren't: an IEnumerable<string> isn't an IEnumerable<object>.

public interface IEnumerable<T> : IEnumerable
{
    new IEnumerator<T> GetEnumerator();
}

public interface IEnumerator<T> : IDisposable, IEnumerator
{
    new T Current { get; }
}
