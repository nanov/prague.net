namespace Prague.Core.Tests.Query;

using Prague.Core;

/// <summary>
///   Rows that do not implement <see cref="ICacheClonable{T}" /> run through the whole engine. Only the eager <c>Cloned</c>
///   terminals ask for it, on the left row. Elsewhere a row without it is shared, not copied.
/// </summary>
[TestFixture]
public class NonClonableRowTests {
	private sealed class Order : ICacheEquatable<Order> {
		public int Id { get; init; }
		public int CustomerId { get; init; }

		public bool CacheEquals(Order? other) => other is not null && other.Id == Id && other.CustomerId == CustomerId;

		public int CacheGetHashCode() => HashCode.Combine(Id, CustomerId);
	}

	private sealed class Customer : ICacheEquatable<Customer> {
		public int Id { get; init; }

		public bool CacheEquals(Customer? other) => other is not null && other.Id == Id;

		public int CacheGetHashCode() => Id;
	}

	private sealed class LegacyOrder : ICacheEquatable<LegacyOrder>, ICacheClonable<LegacyOrder> {
		public int Id { get; init; }
		public int CustomerId { get; init; }

		public bool CacheEquals(LegacyOrder? other) => other is not null && other.Id == Id && other.CustomerId == CustomerId;

		public int CacheGetHashCode() => HashCode.Combine(Id, CustomerId);

		public LegacyOrder Clone() => new() { Id = Id, CustomerId = CustomerId };
	}

	private InMemoryDataCache<int, Order> _orders = null!;
	private CacheSymmetricKeyValueListIndex<int, Order, int> _byCustomer = null!;
	private InMemoryDataCache<int, LegacyOrder> _legacy = null!;
	private CacheSymmetricKeyValueListIndex<int, LegacyOrder, int> _legacyByCustomer = null!;
	private InMemoryDataCache<int, Customer> _customers = null!;

	[SetUp]
	public void SetUp() {
		_orders = new();
		_byCustomer = _orders.CacheSymmetricKeyValueListIndex<int>(static (_, v) => v.CustomerId);
		_legacy = new();
		_legacyByCustomer = _legacy.CacheSymmetricKeyValueListIndex<int>(static (_, v) => v.CustomerId);
		_customers = new();
		// Customer 3 is referenced and missing.
		for (var c = 0; c < 3; c++)
			_customers.AddOrUpdate(c, new() { Id = c });
		for (var i = 0; i < 20; i++) {
			_orders.AddOrUpdate(i, new() { Id = i, CustomerId = i % 4 });
			_legacy.AddOrUpdate(i, new() { Id = i, CustomerId = i % 4 });
		}
	}

	[Test]
	public void Query_Prepared_AndFrozen_ReturnTheResidentRows() {
		var prepared = _orders.Prepare().UseIndex(_byCustomer, 1).Build();
		var frozen = _orders.Prepare().UseIndex(_byCustomer, 1).BuildFrozen();
		foreach (var results in new[] { _orders.Query().UseIndex(_byCustomer, 1).Execute(), prepared.Execute(), frozen.Execute() }) {
			Assert.That(results.Count, Is.EqualTo(5));
			for (var i = 0; i < results.Count; i++) {
				Assert.That(_orders.TryGet(results[i].Id, out var resident), Is.True);
				Assert.That(results[i], Is.SameAs(resident));
			}
		}
	}

	/// <summary>The prepared terminals are members of the query type, so they cannot ask for a clonable row.</summary>
	[Test]
	public void PreparedCloned_SharesTheRows() {
		var prepared = _orders.Prepare().UseIndex(_byCustomer, 1).Build();
		var frozen = _orders.Prepare().UseIndex(_byCustomer, 1).BuildFrozen();
		var lookup = _orders.Prepare().UseIndex(_byCustomer, 1).Where(static o => o.Id == 5).BuildFrozen();
		foreach (var results in new[] { prepared.ExecuteCloned(), prepared.ExecuteCloned(1, 2), frozen.ExecuteCloned(), frozen.ExecuteCloned(1, 2), lookup.ExecuteCloned() }) {
			Assert.That(results.Count, Is.GreaterThan(0));
			for (var i = 0; i < results.Count; i++) {
				Assert.That(_orders.TryGet(results[i].Id, out var resident), Is.True);
				Assert.That(results[i], Is.SameAs(resident));
			}
		}
	}

	[Test]
	public void Joins_Run() {
		var eager = _orders.Query().JoinOne(_byCustomer, _customers).Execute();
		var frozen = _orders.Prepare().JoinOne(_byCustomer, _customers).BuildFrozen().Execute();
		foreach (var results in new[] { eager, frozen }) {
			Assert.That(results.Count, Is.EqualTo(20));
			for (var i = 0; i < results.Count; i++)
				Assert.That(results[i].Right?.Id, Is.EqualTo(results[i].Left.CustomerId == 3 ? null : results[i].Left.CustomerId));
		}
	}

	[TestCase(0, int.MaxValue)]
	[TestCase(2, 7)]
	public void Cloned_CopiesTheClonableLeft_AndSharesTheOtherRight(int skip, int take) {
		var prepared = _legacy.Prepare().JoinOne(_legacyByCustomer, _customers).Build();
		var frozen = _legacy.Prepare().JoinOne(_legacyByCustomer, _customers).BuildFrozen();
		AssertCloned(_legacy.Query().JoinOne(_legacyByCustomer, _customers).ExecuteCloned(skip, take));
		AssertCloned(_legacy.Query().JoinOne(_legacyByCustomer, _customers).ExecutePooledCloned(skip, take));
		AssertCloned(prepared.ExecuteCloned(skip, take));
		AssertCloned(prepared.ExecutePooledCloned(skip, take));
		AssertCloned(frozen.ExecuteCloned(skip, take));
		AssertCloned(frozen.ExecutePooledCloned(skip, take));
	}

	private void AssertCloned(QueryResults<JoinResult<LegacyOrder, Customer?>> results) {
		using var _ = results;
		Assert.That(results.Count, Is.GreaterThan(0));
		for (var i = 0; i < results.Count; i++) {
			var (left, right) = results[i];
			Assert.That(_legacy.TryGet(left.Id, out var resident), Is.True);
			Assert.That(left, Is.Not.SameAs(resident));
			Assert.That(left.CacheEquals(resident), Is.True);
			_customers.TryGet(left.CustomerId, out var customer);
			Assert.That(right, Is.SameAs(customer));
		}
	}
}
