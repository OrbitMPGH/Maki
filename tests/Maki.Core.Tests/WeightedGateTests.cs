namespace Maki.Core.Tests;
public class WeightedGateTests {
    [Fact] public async Task A_waiter_over_the_remaining_budget_waits_for_a_release() { var gate = new WeightedGate(10); await gate.WaitAsync(8, default); var second = gate.WaitAsync(4, default); False(second.IsCompleted); gate.Release(8); await second.WaitAsync(Secs(5)); }
    [Fact] public async Task A_light_waiter_does_not_overtake_a_heavy_one_ahead_of_it() {
        var gate = new WeightedGate(10);
        await gate.WaitAsync(8, default);
        var heavy = gate.WaitAsync(9, default);
        var light = gate.WaitAsync(1, default);
        False(light.IsCompleted);
        gate.Release(8);
        await heavy.WaitAsync(Secs(5));
        await light.WaitAsync(Secs(5));
    }
    [Fact] public async Task Growing_the_budget_lets_waiters_through() { var gate = new WeightedGate(1); await gate.WaitAsync(1, default); var second = gate.WaitAsync(1, default); False(second.IsCompleted); gate.Resize(1); await second.WaitAsync(Secs(5)); }
    [Fact] public async Task Shrinking_below_what_is_taken_holds_waiters_until_enough_is_released() {
        var gate = new WeightedGate(3);
        for (var i = 0; i < 3; i++) { await gate.WaitAsync(1, default); }
        gate.Resize(-2);
        var next = gate.WaitAsync(1, default);
        gate.Release(1);
        gate.Release(1);
        False(next.IsCompleted);
        gate.Release(1);
        await next.WaitAsync(Secs(5));
    }
    [Fact] public async Task A_cancelled_waiter_lets_the_ones_behind_it_through() {
        var gate = new WeightedGate(10);
        await gate.WaitAsync(5, default);
        using var cancel = new CancellationTokenSource();
        var heavy = gate.WaitAsync(9, cancel.Token);
        var light = gate.WaitAsync(5, default);
        False(light.IsCompleted);
        await cancel.CancelAsync();
        await ThrowsAnyAsync<OperationCanceledException>(() => heavy);
        await light.WaitAsync(Secs(5));
    }
    [Fact] public void Weights_round_up_to_whole_megapixels_within_the_budget() { Equal(1, ImageWorkGate.Weigh(10, 10)); Equal(4, ImageWorkGate.Weigh(1600, 2400)); Equal(ImageWorkGate.BudgetMegapixels, ImageWorkGate.Weigh(20_000, 20_000)); }
}
