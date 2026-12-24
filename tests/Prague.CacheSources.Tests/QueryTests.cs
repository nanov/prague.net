namespace Prague.CacheSources.Tests;

using Model;
using NUnit.Framework;
using Prague.Core;

/// <summary>Filters and joins of caches generated in the project that calls them.</summary>
[TestFixture]
public class QueryTests {
	private Shop _shop = null!;

	[SetUp]
	public void SetUp() => _shop = Shop.Filled();

	private static long[] Ids(QueryResults<Order> orders) {
		using (orders) {
			var ids = new long[orders.Count];
			for (var i = 0; i < ids.Length; i++)
				ids[i] = orders[i].Id;
			Array.Sort(ids);
			return ids;
		}
	}

	[Test]
	public void Filters_FindTheRows() {
		var orders = _shop.Orders;
		var from = 15m;
		Assert.Multiple(() => {
			Assert.That(Ids(orders.Query().WithKey(10).ExecutePooled()), Is.EqualTo(new long[] { 10 }));
			Assert.That(Ids(orders.Query().WithId([10, 12]).ExecutePooled()), Is.EqualTo(new long[] { 10, 12 }));
			Assert.That(Ids(orders.Query().WithStatus(OrderStatus.Paid).ExecutePooled()), Is.EqualTo(new long[] { 11, 13 }));
			Assert.That(Ids(orders.Query().WithoutStatus(OrderStatus.Paid).ExecutePooled()), Is.EqualTo(new long[] { 10, 12 }));
			Assert.That(Ids(orders.Query().WithTotal(b => b.Gte(from)).ExecutePooled()), Is.EqualTo(new long[] { 11, 12, 13 }));
			Assert.That(Ids(orders.Query().WithTotal(static b => b.Gte(20m).Lt(40m)).ExecutePooled()), Is.EqualTo(new long[] { 11, 12 }));
			Assert.That(Ids(orders.Query().WithPriority().ExecutePooled()), Is.EqualTo(new long[] { 10, 12 }));
			Assert.That(Ids(orders.Query().WithoutPriority().ExecutePooled()), Is.EqualTo(new long[] { 11, 13 }));
			Assert.That(Ids(orders.Query().WithTags("b").ExecutePooled()), Is.EqualTo(new long[] { 10, 11 }));
			Assert.That(Ids(orders.Query().WithBuyerId(1).WithSellerId(3).ExecutePooled()), Is.EqualTo(new long[] { 11 }));
			Assert.That(_shop.Users.Query().WithEmail("u2@shop").Execute()[0].Id, Is.EqualTo(2));
			Assert.That(_shop.Seats.Query().WithRow(1).Execute().Count, Is.EqualTo(2));
			Assert.That(_shop.Seats.Query().WithSoldAt(static b => b.Gte(new DateTime(2026, 2, 1))).Execute()[0].Hall, Is.EqualTo(2));
			Assert.That(_shop.Seats.Query().WithKey((1, 2)).Execute()[0].Number, Is.EqualTo(2));
		});
	}

	[Test]
	public void AnIndex_FollowsAWrite() {
		_shop.Orders.TryGet(10, out var row);
		var update = row!.ToUpdate();
		update.Status = OrderStatus.Shipped;
		update.Tags.Clear();
		update.BuyerId = 3;
		_shop.Orders.AddOrUpdate(update);

		Assert.That(Ids(_shop.Orders.Query().WithStatus(OrderStatus.Shipped).ExecutePooled()), Is.EqualTo(new long[] { 10 }));
		Assert.That(Ids(_shop.Orders.Query().WithTags("a").ExecutePooled()), Is.Empty);
		Assert.That(Ids(_shop.Orders.Query().WithBuyerId(3).ExecutePooled()), Is.EqualTo(new long[] { 10 }));
	}

	[Test]
	public void TwoLinksToOneTable_AreNamedByTheLink() {
		using var rows = _shop.Orders.Query().WithKey(11).JoinWithUserByBuyerId().JoinWithUserBySellerId().ExecutePooled();
		var row = rows[0];
		Assert.That(row.Order.Id, Is.EqualTo(11));
		Assert.That(row.Buyer!.Id, Is.EqualTo(1));
		Assert.That(row.Seller!.Id, Is.EqualTo(3));
	}

	[Test]
	public void TheOtherSide_IsNamedByTheTableAndTheLink() {
		using var rows = _shop.Users.Query().WithKey(1).JoinWithOrderByBuyerId().CountJoinWithOrderBySellerId().JoinWithProfile().JoinWithSettings().JoinWithSeat().ExecutePooled();
		var row = rows[0];
		Assert.That(row.User.Id, Is.EqualTo(1));
		Assert.That(row.OrdersByBuyer.Count, Is.EqualTo(2));
		Assert.That((int)row.OrderCountBySeller, Is.EqualTo(2));
		Assert.That(row.Profile!.Bio, Is.EqualTo("first"));
		Assert.That(row.Settings!.Dark, Is.True);
		Assert.That(row.Seats.Count, Is.EqualTo(1));
	}

	[Test]
	public void ALinkName_AddsNothingToTheRow() {
		var linked = System.Runtime.CompilerServices.Unsafe.SizeOf<Joined<Joined<JoinRoot<Order>, User?, OrderCache.Links.Buyer>, User?, OrderCache.Links.Seller>>();
		Assert.That(linked, Is.EqualTo(3 * IntPtr.Size));
	}

	[Test]
	public void ASelfReference_IsNamedByItsLink() {
		using var rows = _shop.Categories.Query().WithKey(3).JoinWithCategory().ExecutePooled();
		Assert.That(rows[0].Category.Name, Is.EqualTo("Comics"));
		Assert.That(rows[0].Parent!.Name, Is.EqualTo("Books"));
	}

	[Test]
	public void AUniqueForeignKey_JoinsOneRowBothWays() {
		Assert.That(_shop.Profiles.Query().JoinWithUser().Execute()[0].User!.Id, Is.EqualTo(1));
		Assert.That(_shop.Settings.Query().JoinWithUser().Execute()[0].User!.Id, Is.EqualTo(1));
		Assert.That(_shop.Users.Query().InnerJoinWithProfile().Execute().Count, Is.EqualTo(1));
		Assert.That(_shop.Users.Query().InnerJoinWithSettings().Execute().Count, Is.EqualTo(1));
	}

	[Test]
	public void AListOfForeignKeys_JoinsEachRow() {
		using var rows = _shop.Seats.Query().WithKey((1, 1)).JoinWithUser().ExecutePooled();
		Assert.That(rows[0].Users.Count, Is.EqualTo(2));
	}

	[Test]
	public void AnInnerJoin_DropsRowsWithoutOne_AndAFilterNarrowsIt() {
		Assert.That(_shop.Orders.Query().InnerJoinWithUserByBuyerId().Execute().Count, Is.EqualTo(3));
		using var rows = _shop.Users.Query().WithKey(1).JoinWithOrderByBuyerId(static orders => orders.WithStatus(OrderStatus.Paid)).ExecutePooled();
		Assert.That(rows[0].OrdersByBuyer.Count, Is.EqualTo(1));
		Assert.That(rows[0].OrdersByBuyer[0].Id, Is.EqualTo(11));
	}

	[Test]
	public void ANestedJoin_JoinsTheRowsOfAList() {
		using var rows = _shop.Users.Query().WithKey(1).JoinWithOrderByBuyerId(static orders => orders.JoinWithUserBySellerId()).ExecutePooled();
		var sellers = new List<long>();
		foreach (var order in rows[0].OrdersByBuyer)
			sellers.Add(order.Seller!.Id);
		Assert.That(sellers, Is.EquivalentTo(new long[] { 2, 3 }));
	}

	private readonly record struct ByBuyer(long Buyer);

	[Test]
	public void APreparedQuery_FindsWhatTheEagerOneDoes() {
		using var frozen = _shop.Orders.Prepare<ByBuyer>().WithBuyerId(static a => a.Buyer).JoinWithUserByBuyerId().JoinWithUserBySellerId().BuildFrozen().Execute(new ByBuyer(1));
		var found = new List<(long, long, long)>();
		foreach (var row in frozen)
			found.Add((row.Order.Id, row.Buyer!.Id, row.Seller!.Id));
		Assert.That(found, Is.EquivalentTo(new[] { (10L, 1L, 2L), (11L, 1L, 3L) }));
	}

	[Test]
	public void RowsThatLinkToEachOther_KeepTheirJoinsApart() {
		var registry = new DataCacheRegistryBuilder().Register<TeamCache>().Register<PlayerCache>().Build();
		var teams = registry.GetCache<TeamCache>();
		var players = registry.GetCache<PlayerCache>();
		teams.AddOrUpdate(new Team { Id = 1, CaptainId = 7, rank = 3, outlet = "x" });
		players.AddOrUpdate(new Player { Id = 7, TeamId = 1 });
		players.AddOrUpdate(new Player { Id = 8, TeamId = 1 });

		var team = teams.Query().JoinWithPlayer().JoinWithPlayerByTeamId().Execute()[0];
		Assert.That(team.Player!.Id, Is.EqualTo(7));
		Assert.That(team.PlayersByTeam.Count, Is.EqualTo(2));
		var player = players.Query().WithKey(7).JoinWithTeam().JoinWithTeamByCaptainId().Execute()[0];
		Assert.That(player.Team!.Id, Is.EqualTo(1));
		Assert.That(player.TeamsByCaptain.Count, Is.EqualTo(1));
		Assert.That(teams.Query().Withrank(3).Withoutlet("x").Execute().Count, Is.EqualTo(1));
	}

	/// <summary>Buyers from the last name to the first, then orders by id.</summary>
	private sealed class ByBuyerNameDesc : IComparer<Joined<JoinRoot<Order>, User?, OrderCache.Links.Buyer>> {
		public int Compare(Joined<JoinRoot<Order>, User?, OrderCache.Links.Buyer> x, Joined<JoinRoot<Order>, User?, OrderCache.Links.Buyer> y) {
			var byName = string.CompareOrdinal(y.Slot!.Name, x.Slot!.Name);
			return byName != 0 ? byName : x.Previous.Row.Id.CompareTo(y.Previous.Row.Id);
		}
	}

	[Test]
	public void ASortOverAJoinedRow_ReadsThatRow_WhateverIsJoinedAfterIt() {
		static long[] InOrder<TRow>(QueryResults<TRow> rows, Func<TRow, long> id) {
			using (rows)
				return rows.Select(id).ToArray();
		}
		var sorted = InOrder(_shop.Orders.Query().InnerJoinWithUserByBuyerId().Sort(new ByBuyerNameDesc()).ExecutePooled(), static r => r.Previous.Row.Id);
		Assert.That(sorted, Has.Length.EqualTo(3));

		var eager = _shop.Orders.Query().InnerJoinWithUserByBuyerId().Sort(new ByBuyerNameDesc()).JoinWithUserBySellerId().ExecutePooled();
		Assert.That(InOrder(eager, static r => r.Order.Id), Is.EqualTo(sorted));
		var frozen = _shop.Orders.Prepare().InnerJoinWithUserByBuyerId().Sort(new ByBuyerNameDesc()).JoinWithUserBySellerId().BuildFrozen();
		Assert.That(InOrder(frozen.ExecutePooled(), static r => r.Order.Id), Is.EqualTo(sorted));
	}
}
