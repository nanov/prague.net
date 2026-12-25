namespace Prague.CacheSources.Tests;

using Model;
using Prague.Core;

/// <summary>A registry with every cache of the model, and rows that join each other.</summary>
internal sealed class Shop {
	public readonly CategoryCache Categories;
	public readonly OrderCache Orders;
	public readonly ProfileCache Profiles;
	public readonly SeatStore Seats;
	public readonly SettingsCache Settings;
	public readonly UserCache Users;

	private Shop() {
		var registry = new DataCacheRegistryBuilder()
			.Register<OrderCache>().Register<UserCache>().Register<ProfileCache>()
			.Register<SettingsCache>().Register<CategoryCache>().Register<SeatStore>()
			.Build();
		Orders = registry.GetCache<OrderCache>();
		Users = registry.GetCache<UserCache>();
		Profiles = registry.GetCache<ProfileCache>();
		Settings = registry.GetCache<SettingsCache>();
		Categories = registry.GetCache<CategoryCache>();
		Seats = registry.GetCache<SeatStore>();
	}

	public static Shop Empty() => new();

	/// <summary>Users 1-3, orders 10-13, a profile and settings for user 1, three seats, a chain of categories.</summary>
	public static Shop Filled() {
		var shop = new Shop();
		for (var id = 1; id <= 3; id++)
			shop.Users.AddOrUpdate(new User { Id = id, Name = $"U{id}", Email = $"u{id}@shop", City = id == 3 ? null : "Sofia" });
		shop.Orders.AddOrUpdate(new Order { Id = 10, BuyerId = 1, SellerId = 2, Total = 10, Priority = 1, Tags = ["a", "b"] });
		shop.Orders.AddOrUpdate(new Order { Id = 11, BuyerId = 1, SellerId = 3, Total = 20, Status = OrderStatus.Paid, Tags = ["b"] });
		shop.Orders.AddOrUpdate(new Order { Id = 12, BuyerId = 2, SellerId = 1, Total = 30, Priority = 5 });
		shop.Orders.AddOrUpdate(new Order { Id = 13, BuyerId = 9, SellerId = 1, Total = 40, Status = OrderStatus.Paid });
		shop.Profiles.AddOrUpdate(new Profile { Id = 100, UserId = 1, Bio = "first" });
		shop.Settings.AddOrUpdate(new Settings { UserId = 1, Dark = true });
		shop.Categories.AddOrUpdate(new Category { Id = 1, Name = "All" });
		shop.Categories.AddOrUpdate(new Category { Id = 2, ParentId = 1, Name = "Books" });
		shop.Categories.AddOrUpdate(new Category { Id = 3, ParentId = 2, Name = "Comics" });
		IDataCache<(int Hall, int Number), Seat> seats = shop.Seats; // only a consumer writes a read-only cache
		seats.AddOrUpdate(new Seat { Hall = 1, Number = 1, Row = 1, WatcherIds = [1, 2], SoldAt = new DateTime(2026, 1, 5) });
		seats.AddOrUpdate(new Seat { Hall = 1, Number = 2, Row = 1, WatcherIds = [2] });
		seats.AddOrUpdate(new Seat { Hall = 2, Number = 1, Row = 2, SoldAt = new DateTime(2026, 3, 5) });
		return shop;
	}
}
