namespace System.Collections.Generic;

/// <summary>A list of values that grows as needed, kept in an array.</summary>
public class List<T> : IList<T>, IReadOnlyList<T>
{
    private T[] _items;
    private int _size;
    // Changes with every change, so enumerators can tell the list changed under them.
    private int _version;

    public List() => _items = new T[0];

    public List(int capacity)
    {
        if (capacity < 0)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        _items = new T[capacity];
    }

    public List(IEnumerable<T> collection) : this()
    {
        if (collection == null)
            throw new ArgumentNullException(nameof(collection));
        AddRange(collection);
    }

    public int Count => _size;
    bool ICollection<T>.IsReadOnly => false;

    public int Capacity
    {
        get => _items.Length;
        set
        {
            if (value < _size)
                throw new ArgumentOutOfRangeException(nameof(value));
            if (value == _items.Length)
                return;
            var items = new T[value];
            for (int i = 0; i < _size; i++)
                items[i] = _items[i];
            _items = items;
        }
    }

    public T this[int index]
    {
        get
        {
            if ((uint)index >= (uint)_size)
                throw new ArgumentOutOfRangeException(nameof(index));
            return _items[index];
        }
        set
        {
            if ((uint)index >= (uint)_size)
                throw new ArgumentOutOfRangeException(nameof(index));
            _items[index] = value;
            _version++;
        }
    }

    public void Add(T item)
    {
        if (_size == _items.Length)
            Grow(_size + 1);
        _items[_size++] = item;
        _version++;
    }

    public void AddRange(IEnumerable<T> collection)
    {
        if (collection == null)
            throw new ArgumentNullException(nameof(collection));
        foreach (var item in collection)
            Add(item);
    }

    public void Insert(int index, T item)
    {
        if ((uint)index > (uint)_size)
            throw new ArgumentOutOfRangeException(nameof(index));
        if (_size == _items.Length)
            Grow(_size + 1);
        for (int i = _size; i > index; i--)
            _items[i] = _items[i - 1];
        _items[index] = item;
        _size++;
        _version++;
    }

    public bool Remove(T item)
    {
        int index = IndexOf(item);
        if (index < 0)
            return false;
        RemoveAt(index);
        return true;
    }

    public void RemoveAt(int index)
    {
        if ((uint)index >= (uint)_size)
            throw new ArgumentOutOfRangeException(nameof(index));
        _size--;
        for (int i = index; i < _size; i++)
            _items[i] = _items[i + 1];
        _items[_size] = default;
        _version++;
    }

    /// <summary>Removes every item the predicate is true for; returns how many.</summary>
    public int RemoveAll(Predicate<T> match)
    {
        if (match == null)
            throw new ArgumentNullException(nameof(match));
        int kept = 0;
        for (int i = 0; i < _size; i++)
        {
            if (!match(_items[i]))
                _items[kept++] = _items[i];
        }
        int removed = _size - kept;
        for (int i = kept; i < _size; i++)
            _items[i] = default;
        _size = kept;
        _version++;
        return removed;
    }

    public void Clear()
    {
        for (int i = 0; i < _size; i++)
            _items[i] = default;
        _size = 0;
        _version++;
    }

    public bool Contains(T item) => IndexOf(item) >= 0;

    public int IndexOf(T item)
    {
        var comparer = EqualityComparer<T>.Default;
        for (int i = 0; i < _size; i++)
        {
            if (comparer.Equals(_items[i], item))
                return i;
        }
        return -1;
    }

    public T Find(Predicate<T> match)
    {
        if (match == null)
            throw new ArgumentNullException(nameof(match));
        for (int i = 0; i < _size; i++)
        {
            if (match(_items[i]))
                return _items[i];
        }
        return default;
    }

    public int FindIndex(Predicate<T> match)
    {
        if (match == null)
            throw new ArgumentNullException(nameof(match));
        for (int i = 0; i < _size; i++)
        {
            if (match(_items[i]))
                return i;
        }
        return -1;
    }

    public bool Exists(Predicate<T> match) => FindIndex(match) >= 0;

    public void ForEach(Action<T> action)
    {
        if (action == null)
            throw new ArgumentNullException(nameof(action));
        int version = _version;
        for (int i = 0; i < _size; i++)
        {
            if (version != _version)
                throw new InvalidOperationException("Collection was modified; enumeration operation may not execute.");
            action(_items[i]);
        }
    }

    public void Reverse()
    {
        for (int i = 0, j = _size - 1; i < j; i++, j--)
        {
            T item = _items[i];
            _items[i] = _items[j];
            _items[j] = item;
        }
        _version++;
    }

    public void Sort() => Sort(Comparer<T>.Default);

    public void Sort(Comparison<T> comparison)
    {
        if (comparison == null)
            throw new ArgumentNullException(nameof(comparison));
        Sort(Comparer<T>.Create(comparison));
    }

    /// <summary>Sorts the items (not stably: equal ones may change places).</summary>
    public void Sort(IComparer<T> comparer)
    {
        comparer ??= Comparer<T>.Default;
        Sorting.Sort(_items, 0, _size, comparer);
        _version++;
    }

    public void CopyTo(T[] array, int arrayIndex)
    {
        if (array == null)
            throw new ArgumentNullException(nameof(array));
        if (arrayIndex < 0 || arrayIndex > array.Length - _size)
            throw new ArgumentOutOfRangeException(nameof(arrayIndex));
        for (int i = 0; i < _size; i++)
            array[arrayIndex + i] = _items[i];
    }

    public T[] ToArray()
    {
        var array = new T[_size];
        CopyTo(array, 0);
        return array;
    }

    private void Grow(int needed)
    {
        int capacity = _items.Length == 0 ? 4 : _items.Length * 2;
        Capacity = capacity < needed ? needed : capacity;
    }

    public Enumerator GetEnumerator() => new Enumerator(this);
    IEnumerator<T> IEnumerable<T>.GetEnumerator() => new Enumerator(this);
    IEnumerator IEnumerable.GetEnumerator() => new Enumerator(this);

    /// <summary>Goes through the list's items; throws if the list changes meanwhile.</summary>
    public struct Enumerator : IEnumerator<T>
    {
        private readonly List<T> _list;
        private readonly int _version;
        private int _index;
        private T _current;

        internal Enumerator(List<T> list)
        {
            _list = list;
            _version = list._version;
            _index = 0;
            _current = default;
        }

        public T Current => _current;
        object IEnumerator.Current => _current;

        public bool MoveNext()
        {
            if (_version != _list._version)
                throw new InvalidOperationException("Collection was modified; enumeration operation may not execute.");
            if (_index >= _list._size)
                return false;
            _current = _list._items[_index++];
            return true;
        }

        public void Reset()
        {
            _index = 0;
            _current = default;
        }

        public void Dispose() { }
    }
}

/// <summary>Sorting arrays: an introsort-like quicksort, with insertion sort for short runs.</summary>
internal static class Sorting
{
    public static void Sort<T>(T[] items, int start, int length, IComparer<T> comparer)
    {
        if (length > 1)
            QuickSort(items, start, start + length - 1, comparer);
    }

    private static void QuickSort<T>(T[] items, int low, int high, IComparer<T> comparer)
    {
        while (high - low > 16)
        {
            // The median of three as the pivot, moved to high - 1.
            int middle = low + (high - low) / 2;
            if (comparer.Compare(items[middle], items[low]) < 0)
                Swap(items, middle, low);
            if (comparer.Compare(items[high], items[low]) < 0)
                Swap(items, high, low);
            if (comparer.Compare(items[high], items[middle]) < 0)
                Swap(items, high, middle);
            Swap(items, middle, high - 1);
            T pivot = items[high - 1];

            int i = low, j = high - 1;
            while (true)
            {
                while (comparer.Compare(items[++i], pivot) < 0) { }
                while (comparer.Compare(pivot, items[--j]) < 0) { }
                if (i >= j)
                    break;
                Swap(items, i, j);
            }
            Swap(items, i, high - 1);

            // Recurse into the smaller side, loop on the bigger: the stack stays shallow.
            if (i - low < high - i)
            {
                QuickSort(items, low, i - 1, comparer);
                low = i + 1;
            }
            else
            {
                QuickSort(items, i + 1, high, comparer);
                high = i - 1;
            }
        }
        for (int i = low + 1; i <= high; i++)
        {
            T item = items[i];
            int j = i - 1;
            while (j >= low && comparer.Compare(items[j], item) > 0)
            {
                items[j + 1] = items[j];
                j--;
            }
            items[j + 1] = item;
        }
    }

    private static void Swap<T>(T[] items, int a, int b)
    {
        T item = items[a];
        items[a] = items[b];
        items[b] = item;
    }
}
