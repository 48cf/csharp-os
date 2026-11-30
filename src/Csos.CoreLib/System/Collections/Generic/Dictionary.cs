namespace System.Collections.Generic;

/// <summary>
/// A hash table mapping keys to values: an array of buckets, each the start of a chain of
/// entries in an entries array, linked by index. Removed entries go on a free list for reuse.
/// </summary>
public class Dictionary<TKey, TValue> : IEnumerable<KeyValuePair<TKey, TValue>>, IReadOnlyCollection<KeyValuePair<TKey, TValue>>
{
    private struct Entry
    {
        public int HashCode;
        /// <summary>The next entry in the chain, or -1; for a free entry, the next free one (as -3 - index).</summary>
        public int Next;
        public TKey Key;
        public TValue Value;
    }

    // The index of each bucket's first entry, plus 1 (so 0, the default, is an empty bucket).
    private int[] _buckets;
    private Entry[] _entries;
    // Entries [0, _used) have been used; the free ones among them are a list from _freeList.
    private int _used;
    private int _freeList = -1;
    private int _freeCount;
    private int _version;
    private readonly IEqualityComparer<TKey> _comparer;

    public Dictionary() : this(0, null) { }
    public Dictionary(int capacity) : this(capacity, null) { }
    public Dictionary(IEqualityComparer<TKey> comparer) : this(0, comparer) { }

    public Dictionary(int capacity, IEqualityComparer<TKey> comparer)
    {
        if (capacity < 0)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        _comparer = comparer ?? EqualityComparer<TKey>.Default;
        int size = 3;
        while (size < capacity)
            size = size * 2 + 1;
        _buckets = new int[size];
        _entries = new Entry[size];
    }

    public int Count => _used - _freeCount;
    public IEqualityComparer<TKey> Comparer => _comparer;

    public TValue this[TKey key]
    {
        get
        {
            int index = FindEntry(key);
            if (index < 0)
                throw new KeyNotFoundException("The given key '" + key.ToString() + "' was not present in the dictionary.");
            return _entries[index].Value;
        }
        set => Insert(key, value, add: false);
    }

    /// <summary>Adds the key and value; throws ArgumentException if the key is already there.</summary>
    public void Add(TKey key, TValue value) => Insert(key, value, add: true);

    /// <summary>Adds the key and value unless the key is already there; returns whether it added them.</summary>
    public bool TryAdd(TKey key, TValue value)
    {
        if (FindEntry(key) >= 0)
            return false;
        Insert(key, value, add: true);
        return true;
    }

    public bool TryGetValue(TKey key, out TValue value)
    {
        int index = FindEntry(key);
        if (index < 0)
        {
            value = default;
            return false;
        }
        value = _entries[index].Value;
        return true;
    }

    public bool ContainsKey(TKey key) => FindEntry(key) >= 0;

    public bool ContainsValue(TValue value)
    {
        var comparer = EqualityComparer<TValue>.Default;
        for (int i = 0; i < _used; i++)
        {
            if (_entries[i].Next >= -1 && comparer.Equals(_entries[i].Value, value))
                return true;
        }
        return false;
    }

    public bool Remove(TKey key) => Remove(key, out _);

    public bool Remove(TKey key, out TValue value)
    {
        if (key == null)
            throw new ArgumentNullException(nameof(key));
        int hashCode = _comparer.GetHashCode(key) & 0x7FFFFFFF;
        ref int bucket = ref _buckets[hashCode % _buckets.Length];
        int previous = -1;
        for (int i = bucket - 1; i >= 0; previous = i, i = _entries[i].Next)
        {
            ref Entry entry = ref _entries[i];
            if (entry.HashCode != hashCode || !_comparer.Equals(entry.Key, key))
                continue;
            if (previous < 0)
                bucket = entry.Next + 1;
            else
                _entries[previous].Next = entry.Next;
            value = entry.Value;
            entry.Key = default;
            entry.Value = default;
            entry.Next = -3 - _freeList;
            _freeList = i;
            _freeCount++;
            _version++;
            return true;
        }
        value = default;
        return false;
    }

    public void Clear()
    {
        if (_used == 0)
            return;
        for (int i = 0; i < _buckets.Length; i++)
            _buckets[i] = 0;
        for (int i = 0; i < _used; i++)
            _entries[i] = default;
        _used = 0;
        _freeList = -1;
        _freeCount = 0;
        _version++;
    }

    private int FindEntry(TKey key)
    {
        if (key == null)
            throw new ArgumentNullException(nameof(key));
        int hashCode = _comparer.GetHashCode(key) & 0x7FFFFFFF;
        for (int i = _buckets[hashCode % _buckets.Length] - 1; i >= 0; i = _entries[i].Next)
        {
            if (_entries[i].HashCode == hashCode && _comparer.Equals(_entries[i].Key, key))
                return i;
        }
        return -1;
    }

    private void Insert(TKey key, TValue value, bool add)
    {
        if (key == null)
            throw new ArgumentNullException(nameof(key));
        int hashCode = _comparer.GetHashCode(key) & 0x7FFFFFFF;
        for (int i = _buckets[hashCode % _buckets.Length] - 1; i >= 0; i = _entries[i].Next)
        {
            if (_entries[i].HashCode == hashCode && _comparer.Equals(_entries[i].Key, key))
            {
                if (add)
                    throw new ArgumentException("An item with the same key has already been added. Key: " + key.ToString());
                _entries[i].Value = value;
                _version++;
                return;
            }
        }

        int index;
        if (_freeCount > 0)
        {
            index = _freeList;
            _freeList = -3 - _entries[index].Next;
            _freeCount--;
        }
        else
        {
            if (_used == _entries.Length)
                Resize();
            index = _used++;
        }
        ref int bucket = ref _buckets[hashCode % _buckets.Length];
        ref Entry entry = ref _entries[index];
        entry.HashCode = hashCode;
        entry.Next = bucket - 1;
        entry.Key = key;
        entry.Value = value;
        bucket = index + 1;
        _version++;
    }

    /// <summary>About doubles the table, and puts each entry in its new bucket.</summary>
    private void Resize()
    {
        int size = _entries.Length * 2 + 1;
        var entries = new Entry[size];
        for (int i = 0; i < _used; i++)
            entries[i] = _entries[i];
        var buckets = new int[size];
        for (int i = 0; i < _used; i++)
        {
            ref int bucket = ref buckets[entries[i].HashCode % size];
            entries[i].Next = bucket - 1;
            bucket = i + 1;
        }
        _buckets = buckets;
        _entries = entries;
    }

    public KeyCollection Keys => new KeyCollection(this);
    public ValueCollection Values => new ValueCollection(this);

    public Enumerator GetEnumerator() => new Enumerator(this);
    IEnumerator<KeyValuePair<TKey, TValue>> IEnumerable<KeyValuePair<TKey, TValue>>.GetEnumerator() => new Enumerator(this);
    IEnumerator IEnumerable.GetEnumerator() => new Enumerator(this);

    /// <summary>Goes through the key and value pairs, in no particular order; throws if the dictionary changes meanwhile.</summary>
    public struct Enumerator : IEnumerator<KeyValuePair<TKey, TValue>>
    {
        private readonly Dictionary<TKey, TValue> _dictionary;
        private readonly int _version;
        private int _index;
        private KeyValuePair<TKey, TValue> _current;

        internal Enumerator(Dictionary<TKey, TValue> dictionary)
        {
            _dictionary = dictionary;
            _version = dictionary._version;
            _index = 0;
            _current = default;
        }

        public KeyValuePair<TKey, TValue> Current => _current;
        object IEnumerator.Current => _current;

        public bool MoveNext()
        {
            if (_version != _dictionary._version)
                throw new InvalidOperationException("Collection was modified; enumeration operation may not execute.");
            while (_index < _dictionary._used)
            {
                ref Entry entry = ref _dictionary._entries[_index++];
                if (entry.Next >= -1)
                {
                    _current = new KeyValuePair<TKey, TValue>(entry.Key, entry.Value);
                    return true;
                }
            }
            return false;
        }

        public void Reset()
        {
            _index = 0;
            _current = default;
        }

        public void Dispose() { }
    }

    /// <summary>The dictionary's keys.</summary>
    public sealed class KeyCollection(Dictionary<TKey, TValue> dictionary) : IEnumerable<TKey>
    {
        public int Count => dictionary.Count;
        public KeyEnumerator GetEnumerator() => new KeyEnumerator(dictionary);
        IEnumerator<TKey> IEnumerable<TKey>.GetEnumerator() => new KeyEnumerator(dictionary);
        IEnumerator IEnumerable.GetEnumerator() => new KeyEnumerator(dictionary);
    }

    public struct KeyEnumerator : IEnumerator<TKey>
    {
        private Enumerator _inner;
        internal KeyEnumerator(Dictionary<TKey, TValue> dictionary) => _inner = new Enumerator(dictionary);
        public TKey Current => _inner.Current.Key;
        object IEnumerator.Current => Current;
        public bool MoveNext() => _inner.MoveNext();
        public void Reset() => _inner.Reset();
        public void Dispose() { }
    }

    /// <summary>The dictionary's values.</summary>
    public sealed class ValueCollection(Dictionary<TKey, TValue> dictionary) : IEnumerable<TValue>
    {
        public int Count => dictionary.Count;
        public ValueEnumerator GetEnumerator() => new ValueEnumerator(dictionary);
        IEnumerator<TValue> IEnumerable<TValue>.GetEnumerator() => new ValueEnumerator(dictionary);
        IEnumerator IEnumerable.GetEnumerator() => new ValueEnumerator(dictionary);
    }

    public struct ValueEnumerator : IEnumerator<TValue>
    {
        private Enumerator _inner;
        internal ValueEnumerator(Dictionary<TKey, TValue> dictionary) => _inner = new Enumerator(dictionary);
        public TValue Current => _inner.Current.Value;
        object IEnumerator.Current => Current;
        public bool MoveNext() => _inner.MoveNext();
        public void Reset() => _inner.Reset();
        public void Dispose() { }
    }
}
