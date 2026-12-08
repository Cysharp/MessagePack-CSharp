using MessagePack;

namespace MessagePack.Tests.Trimmed;

// A collection expression assigned to IReadOnlyList<T> or IEnumerable<T> is an instance of a list the compiler
// synthesizes into this assembly, and the runtime-type paths serialize it as the IReadOnlyList<T> it implements
// (RuntimeTypeView, issue 2216). That view finds the interface with GetInterfaces on a type the trimmer has been
// through, so the published executable is where it shows whether the interface is still there to find.
public class TrimmedCollectionExpressionTests
{
    [Fact]
    public void ObjectSlot()
    {
        IReadOnlyList<TrimColor> list = [TrimColor.Red, TrimColor.Green];
        Assert.Equal(new byte[] { 0x92, 0x00, 0x01 }, Trimmed.Serialize<object>(list, Chains.Default));

        // nothing in this method names IReadOnlyList<T>
        IEnumerable<TrimColor> enumerable = [TrimColor.Green, TrimColor.Red];
        Assert.Equal(new byte[] { 0x92, 0x01, 0x00 }, Trimmed.Serialize<object>(enumerable, Chains.Default));

        IEnumerable<int> single = [7];
        Assert.Equal(new byte[] { 0x91, 0x07 }, Trimmed.Serialize<object>(single, Chains.Contractless));
    }

    // a lazy sequence is viewed the same way: the iterator class of System.Linq, and the state machine of a yield
    // method, as the IEnumerable<T> they implement
    [Fact]
    public void LazySequences()
    {
        IEnumerable<TrimColor> linq = new[] { TrimColor.Red, TrimColor.Green, TrimColor.Red }.Where(static x => x == TrimColor.Red);
        Assert.Equal(new byte[] { 0x92, 0x00, 0x00 }, Trimmed.Serialize<object>(linq, Chains.Default));
        Assert.Equal(new byte[] { 0x92, 0x00, 0x00 }, Trimmed.Serialize<object>(linq, Chains.Contractless));
        Assert.Equal(new byte[] { 0x92, 0x01, 0x00 }, Trimmed.Serialize<object>(Yielded(), Chains.Contractless));

        static IEnumerable<TrimColor> Yielded()
        {
            yield return TrimColor.Green;
            yield return TrimColor.Red;
        }
    }

    [Fact]
    public void ByRuntimeType()
    {
        IEnumerable<TrimColor> enumerable = [TrimColor.Green, TrimColor.Red];
        Assert.Equal(new byte[] { 0x92, 0x01, 0x00 }, MessagePackSerializer.Serialize(enumerable.GetType(), enumerable, Chains.Default));
    }
}
