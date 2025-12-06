using BenchmarkDotNet.Attributes;

namespace MainListBench;

public interface IListItem
{
    string Title { get; }
}

public class MockListItem : IListItem
{
    public string Title { get; set; } = string.Empty;
    public override string ToString() => Title;
}

public struct Scored<T>
{
    public T Item { get; set; }
    public int Score { get; set; }
}

// Wrapper for stable sorting
public readonly struct StableScoredItem(IListItem item, int score, int originalIndex) : IComparable<StableScoredItem>
{
    public readonly IListItem Item = item;
    public readonly int Score = score;
    public readonly int OriginalIndex = originalIndex;

    public int CompareTo(StableScoredItem other)
    {
        int scoreComparison = other.Score.CompareTo(Score);
        if (scoreComparison != 0)
        {
            return scoreComparison;
        }
        return OriginalIndex.CompareTo(other.OriginalIndex);
    }
}

[MemoryDiagnoser]
public class SearchPathBenchmark
{
    private const int AppResultLimit = 10;

    private List<Scored<IListItem>>? _filteredItems;
    private List<Scored<IListItem>>? _scoredFallbackItems;
    private List<Scored<IListItem>>? _filteredApps;
    private List<Scored<IListItem>>? _fallbackItems;

    [Params(10, 100, 1000, 5000)]
    public int ItemCount;

    [GlobalSetup]
    public void Setup()
    {
        var rnd = new Random(42);

        List<Scored<IListItem>> CreateList(string prefix, int count)
        {
            var list = new List<Scored<IListItem>>(count);
            for (int i = 0; i < count; i++)
            {
                int score = (rnd.Next(0, 20)) * 50; // quantize scores to guarantee some ties
                list.Add(new Scored<IListItem>
                {
                    Item = new MockListItem { Title = $"{prefix}_Item_{i}-{score}" },
                    Score = score
                });
            }

            return list.OrderByDescending(x => x.Score).ToList();
        }

        _filteredItems = CreateList("Filtered", ItemCount);
        _scoredFallbackItems = CreateList("ScoredFallback", 25);
        _filteredApps = CreateList("FilteredApp", ItemCount);
        _fallbackItems = CreateList("FallbackBottom", 25);

        // Add explicit ties to test stable sorting.
        _filteredItems[5] = new Scored<IListItem>
        {
            Score = 777,
            Item = new MockListItem { Title = "Filtered_Tie_777" }
        };
        _scoredFallbackItems[3] = new Scored<IListItem>
        {
            Score = 777,
            Item = new MockListItem { Title = "ScoredFallback_Tie_777" }
        };

        // Re-sort to maintain sorted invariant after manual changes.
        _filteredItems = _filteredItems.OrderByDescending(s => s.Score).ToList();
        _scoredFallbackItems = _scoredFallbackItems.OrderByDescending(s => s.Score).ToList();

        // Create empty fallback item to ensure filtering step works.
        _fallbackItems[2] = new Scored<IListItem>
        {
            Score = 500,
            Item = new MockListItem { Title = "" }
        };
    }

    /// <summary>
    /// Current LINQ-based list retrieval code.
    /// </summary>
    [Benchmark(Baseline = true)]
    public IListItem[] LinqImplementation()
    {
        var limitedApps = new List<Scored<IListItem>>();

        if (_filteredApps?.Count > 0)
        {
            limitedApps = _filteredApps.OrderByDescending(s => s.Score).Take(AppResultLimit).ToList();
        }

        var items = Enumerable.Empty<Scored<IListItem>>()
                        .Concat(_filteredItems is not null ? _filteredItems : [])
                        .Concat(_scoredFallbackItems is not null ? _scoredFallbackItems : [])
                        .Concat(limitedApps)
                        .OrderByDescending(o => o.Score)
                        .Concat(_fallbackItems is not null ? _fallbackItems.Where(w => !string.IsNullOrEmpty(w.Item.Title)) : [])
                        .Select(s => s.Item)
                        .ToArray();
        return items;
    }

    private int GetNonEmptyFallbackItemsCount()
    {
        int fallbackItemsCount = 0;

        if (_fallbackItems is not null)
        {
            for (int i = 0; i < _fallbackItems.Count; i++)
            {
                if (!string.IsNullOrEmpty(_fallbackItems[i].Item.Title))
                {
                    fallbackItemsCount++;
                }
            }
        }

        return fallbackItemsCount;
    }

    /// <summary>
    /// Approach based on filling a pre-sized result array and using Array.Sort() to
    /// avoid List and enumerator allocations.
    /// </summary>
    [Benchmark]
    public IListItem[] ArrayImplementation()
    {
        int appCount = _filteredApps?.Count ?? 0;
        int actualAppsToAdd = appCount > AppResultLimit ? AppResultLimit : appCount;

        int mainCount = (_filteredItems?.Count ?? 0) +
                        (_scoredFallbackItems?.Count ?? 0) +
                        actualAppsToAdd;

        int totalCount = mainCount + GetNonEmptyFallbackItemsCount();

        var sortBuffer = new StableScoredItem[mainCount];
        var result = new IListItem[totalCount];

        int writeIndex = 0;
        int stabilityIndex = 0;

        if (_filteredItems is not null)
        {
            for (int i = 0; i < _filteredItems.Count; i++)
            {
                var item = _filteredItems[i];
                sortBuffer[writeIndex++] = new StableScoredItem(item.Item, item.Score, stabilityIndex++);
            }
        }

        if (_scoredFallbackItems is not null)
        {
            for (int i = 0; i < _scoredFallbackItems.Count; i++)
            {
                var item = _scoredFallbackItems[i];
                sortBuffer[writeIndex++] = new StableScoredItem(item.Item, item.Score, stabilityIndex++);
            }
        }

        if (_filteredApps is not null && _filteredApps.Count > 0)
        {
            for (int i = 0; i < actualAppsToAdd; i++)
            {
                var item = _filteredApps[i];
                sortBuffer[writeIndex++] = new StableScoredItem(item.Item, item.Score, stabilityIndex++);
            }
        }

        Array.Sort(sortBuffer);

        for (int i = 0; i < sortBuffer.Length; i++)
        {
            result[i] = sortBuffer[i].Item;
        }

        // Append filtered fallback items.
        if (_fallbackItems is not null)
        {
            int fallbackDestinationIndex = sortBuffer.Length;
            for (int i = 0; i < _fallbackItems.Count; i++)
            {
                var item = _fallbackItems[i].Item;
                if (!string.IsNullOrEmpty(item.Title))
                {
                    result[fallbackDestinationIndex++] = item;
                }
            }
        }

        return result;
    }

    /// <summary>
    /// 3-way merge with stable sort. This avoids re-sorting already-sorted lists.
    /// Maintains stability by preferring earlier lists when scores are equal.
    /// </summary>
    [Benchmark]
    public IListItem[] MergeImplementation()
    {
        int len1 = _filteredItems?.Count ?? 0;
        int len2 = _scoredFallbackItems?.Count ?? 0;
        int len3 = Math.Min(_filteredApps?.Count ?? 0, AppResultLimit);

        // Allocate the entire result array up-front.
        int totalCount = len1 + len2 + len3 + GetNonEmptyFallbackItemsCount();
        var result = new IListItem[totalCount];

        // Three-way stable merge of already-sorted lists.
        int idx1 = 0, idx2 = 0, idx3 = 0;
        int writePos = 0;

        // Merge while all three lists have items. To maintain a stable sort, the
        // priority is: list1 > list2 > list3 when scores are equal.
        while (idx1 < len1 && idx2 < len2 && idx3 < len3)
        {
            int score1 = _filteredItems![idx1].Score;
            int score2 = _scoredFallbackItems![idx2].Score;
            int score3 = _filteredApps![idx3].Score;

            if (score1 >= score2 && score1 >= score3)
            {
                result[writePos++] = _filteredItems[idx1++].Item;
            }
            else if (score2 >= score3)
            {
                result[writePos++] = _scoredFallbackItems[idx2++].Item;
            }
            else
            {
                result[writePos++] = _filteredApps[idx3++].Item;
            }
        }

        // Two-way merges for remaining pairs.
        while (idx1 < len1 && idx2 < len2)
        {
            if (_filteredItems![idx1].Score >= _scoredFallbackItems![idx2].Score)
            {
                result[writePos++] = _filteredItems[idx1++].Item;
            }
            else
            {
                result[writePos++] = _scoredFallbackItems[idx2++].Item;
            }
        }

        while (idx1 < len1 && idx3 < len3)
        {
            if (_filteredItems![idx1].Score >= _filteredApps![idx3].Score)
            {
                result[writePos++] = _filteredItems[idx1++].Item;
            }
            else
            {
                result[writePos++] = _filteredApps[idx3++].Item;
            }
        }

        while (idx2 < len2 && idx3 < len3)
        {
            if (_scoredFallbackItems![idx2].Score >= _filteredApps![idx3].Score)
            {
                result[writePos++] = _scoredFallbackItems[idx2++].Item;
            }
            else
            {
                result[writePos++] = _filteredApps[idx3++].Item;
            }
        }

        // Copy remaining items from each list.
        while (idx1 < len1)
        {
            result[writePos++] = _filteredItems![idx1++].Item;
        }

        while (idx2 < len2)
        {
            result[writePos++] = _scoredFallbackItems![idx2++].Item;
        }

        while (idx3 < len3)
        {
            result[writePos++] = _filteredApps![idx3++].Item;
        }

        // Append filtered fallback items.
        if (_fallbackItems is not null)
        {
            for (int i = 0; i < _fallbackItems.Count; i++)
            {
                var item = _fallbackItems[i].Item;
                if (!string.IsNullOrEmpty(item.Title))
                {
                    result[writePos++] = item;
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Simplified merge using a min-heap for k-way merge with stable sorting. Good for
    /// many input lists, but has overhead for just 3 lists.
    /// </summary>
    [Benchmark]
    public IListItem[] HeapMergeImplementation()
    {
        int appCount = _filteredApps?.Count ?? 0;
        int actualAppsToAdd = Math.Min(appCount, AppResultLimit);

        int mainCount = (_filteredItems?.Count ?? 0) +
                        (_scoredFallbackItems?.Count ?? 0) +
                        actualAppsToAdd;

        int totalCount = mainCount + GetNonEmptyFallbackItemsCount();

        var result = new IListItem[totalCount];

        // Priority queue for k-way merge (max heap by score, then by list priority for
        // stability). To achieve a stable sort, a lower list ID = higher priority.
        var heap = new PriorityQueue<(IListItem item, int listId, int itemIndex), (int score, int listId)>(
            Comparer<(int score, int listId)>.Create((a, b) =>
            {
                // Sort by score descending (higher scores first).
                int scoreComp = b.score.CompareTo(a.score);
                if (scoreComp != 0)
                {
                    return scoreComp;
                }
                // If scores equal, prefer lower list ID.
                return a.listId.CompareTo(b.listId);
            })
        );

        int[] indices = new int[3];
        var lists = new List<Scored<IListItem>>?[]
        {
            _filteredItems,
            _scoredFallbackItems,
            _filteredApps
        };
        var limits = new int[]
        {
            _filteredItems?.Count ?? 0,
            _scoredFallbackItems?.Count ?? 0,
            actualAppsToAdd
        };

        // Initialize heap with first element from each list.
        for (int listId = 0; listId < 3; listId++)
        {
            var list = lists[listId];
            if (limits[listId] > 0 && list != null)
            {
                var item = list[0];
                heap.Enqueue((item.Item, listId, 0), (item.Score, listId));
                indices[listId] = 1;
            }
        }

        int writePos = 0;

        // Merge using heap.
        while (heap.Count > 0)
        {
            var (item, listId, itemIndex) = heap.Dequeue();
            result[writePos++] = item;

            // Add next item from same list.
            if (indices[listId] < limits[listId])
            {
                var list = lists[listId]!;
                var nextItem = list[indices[listId]];
                heap.Enqueue((nextItem.Item, listId, indices[listId]), (nextItem.Score, listId));
                indices[listId]++;
            }
        }

        // Append fallback items.
        if (_fallbackItems is not null)
        {
            for (int i = 0; i < _fallbackItems.Count; i++)
            {
                var item = _fallbackItems[i].Item;
                if (!string.IsNullOrEmpty(item.Title))
                {
                    result[writePos++] = item;
                }
            }
        }

        return result;
    }
}

public class Program
{
    public static void Main(string[] args)
    {
        VerifyCorrectness();

        BenchmarkDotNet.Running.BenchmarkRunner.Run<SearchPathBenchmark>();
    }

    private static void VerifyCorrectness()
    {
        var benchmark = new SearchPathBenchmark
        {
            ItemCount = 100
        };
        benchmark.Setup();

        var linqResult = benchmark.LinqImplementation();
        var arrayResult = benchmark.ArrayImplementation();
        var mergeResult = benchmark.MergeImplementation();
        var heapResult = benchmark.HeapMergeImplementation();

        static void Compare(IListItem[] expected, IListItem[] actual, string name)
        {
            if (expected.Length != actual.Length)
            {
                throw new Exception($"{name} has different length! Expected: {expected.Length}, Actual: {actual.Length}");
            }

            for (int i = 0; i < expected.Length; i++)
            {
                if (expected[i].Title != actual[i].Title)
                {
                    throw new Exception($"{name} differs at index {i}: '{expected[i].Title}' != '{actual[i].Title}'");
                }
            }
        }

        Compare(linqResult, arrayResult, "ArrayImplementation");
        Compare(linqResult, mergeResult, "MergeImplementation");
        Compare(linqResult, heapResult, "HeapMergeImplementation");

        Console.WriteLine("✓ Correctness verified: All implementations produce the same results.");
    }
}