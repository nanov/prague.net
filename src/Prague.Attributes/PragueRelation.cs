namespace Prague.Core;

/// <summary>How rows are linked by a foreign key, read from the rows that hold the key.</summary>
public enum PragueRelation {
	/// <summary>At most one row holds each target key: a <c>UserProfile.UserId</c>.</summary>
	OneToOne,

	/// <summary>Many rows can hold the same target key, and each holds one: an <c>Order.CustomerId</c>.</summary>
	ManyToOne,

	/// <summary>A row holds a list of target keys, and many rows can hold the same one: a <c>Book.AuthorIds</c>.</summary>
	ManyToMany
}
