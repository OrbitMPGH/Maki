namespace Maki.Metadata.Tests;
public class JaggedIntsTests {
    [Fact] public void From_FlattensRowsAndKeepsTheirBoundaries() { var jagged = JaggedInts.From([[1, 2, 3], [], [4], [5, 6]]); Equal(4, jagged.Count); Equal([1, 2, 3], jagged[0].ToArray()); Empty(jagged[1].ToArray()); Equal([4], jagged[2].ToArray()); Equal([5, 6], jagged[3].ToArray()); }
    [Fact] public void From_TreatsANullRowAsEmptyWithoutShiftingTheRest() { var jagged = JaggedInts.From([[7], null, [8, 9]]); Equal(3, jagged.Count); Equal([7], jagged[0].ToArray()); Empty(jagged[1].ToArray()); Equal([8, 9], jagged[2].ToArray()); }
    [Fact] public void Empty_HasNoRows() { Equal(0, JaggedInts.Empty.Count); Equal(0, JaggedInts.From([]).Count); }
}
