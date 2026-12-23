namespace Prague.Codegen;

using System;
using System.Collections.Generic;

/// <summary>
///   The English plural of a type name, for the slot of a <c>JoinMany</c>: <c>OrderLine</c> → <c>OrderLines</c>,
///   <c>SalesPerson</c> → <c>SalesPeople</c>, <c>Analysis</c> → <c>Analyses</c>. Only the last PascalCase word changes
///   (the one before <c>Of</c> in <c>BillOfLading</c>). A name that is already plural or has no plural
///   (<c>OrderDetails</c>, <c>News</c>, <c>Metadata</c>) stays as it is. The words listed are the ones the spelling
///   rules get wrong.
/// </summary>
internal static class EnglishPlural {
	private static readonly Dictionary<string, string> Irregular = new(StringComparer.Ordinal) {
		["foot"] = "feet", ["tooth"] = "teeth", ["goose"] = "geese", ["mouse"] = "mice", ["louse"] = "lice",
		["ox"] = "oxen", ["die"] = "dice", ["passerby"] = "passersby", ["quiz"] = "quizzes", ["whiz"] = "whizzes", ["fez"] = "fezzes",
		["elf"] = "elves", ["self"] = "selves", ["scarf"] = "scarves", ["sheaf"] = "sheaves",
		// Greek and Latin, where the classical plural is the usual one. index → indexes follows the rules.
		["matrix"] = "matrices", ["vertex"] = "vertices", ["appendix"] = "appendices",
		["datum"] = "data", ["medium"] = "media", ["bacterium"] = "bacteria", ["curriculum"] = "curricula", ["memorandum"] = "memoranda",
		["addendum"] = "addenda", ["erratum"] = "errata", ["stratum"] = "strata", ["criterion"] = "criteria", ["phenomenon"] = "phenomena",
		["radius"] = "radii", ["nucleus"] = "nuclei", ["stimulus"] = "stimuli", ["alumnus"] = "alumni", ["cactus"] = "cacti",
		["fungus"] = "fungi", ["locus"] = "loci", ["corpus"] = "corpora", ["genus"] = "genera",
		// -is that takes -es at the end instead of changing to it.
		["iris"] = "irises", ["trellis"] = "trellises", ["pelvis"] = "pelvises", ["metropolis"] = "metropolises",
		// -s, singular: any other word ending so reads as a plural already.
		["lens"] = "lenses", ["summons"] = "summonses", ["alias"] = "aliases", ["atlas"] = "atlases", ["bias"] = "biases",
		["canvas"] = "canvases", ["gas"] = "gases", ["cosmos"] = "cosmoses", ["rhinoceros"] = "rhinoceroses",
		// -o that takes -es.
		["hero"] = "heroes", ["superhero"] = "superheroes", ["potato"] = "potatoes", ["tomato"] = "tomatoes", ["echo"] = "echoes",
		["veto"] = "vetoes", ["torpedo"] = "torpedoes", ["embargo"] = "embargoes", ["cargo"] = "cargoes", ["mosquito"] = "mosquitoes",
		["volcano"] = "volcanoes", ["tornado"] = "tornadoes", ["domino"] = "dominoes",
		// -ch said as k.
		["stomach"] = "stomachs", ["monarch"] = "monarchs", ["patriarch"] = "patriarchs", ["matriarch"] = "matriarchs", ["epoch"] = "epochs",
	};

	/// <summary>Endings that carry their plural into a longer word: <c>Salesperson</c>, <c>Grandchild</c>, <c>Bookshelf</c>.</summary>
	private static readonly (string Singular, string Plural)[] IrregularEndings = [
		("person", "people"), ("child", "children"), ("man", "men"), ("tech", "techs"),
		("shelf", "shelves"), ("wife", "wives"), ("knife", "knives"), ("life", "lives"), ("wolf", "wolves"),
		("leaf", "leaves"), ("loaf", "loaves"), ("thief", "thieves"), ("calf", "calves"), ("half", "halves")
	];

	private static readonly HashSet<string> RegularMan = new(StringComparer.Ordinal) {
		"human", "german", "roman", "norman", "shaman", "talisman", "ottoman", "caiman"
	};

	private static readonly HashSet<string> RegularMen = new(StringComparer.Ordinal) { "specimen", "regimen", "abdomen", "omen" };

	/// <summary>Words with no plural of their own, and plurals no ending gives away.</summary>
	private static readonly HashSet<string> Unchanged = new(StringComparer.Ordinal) {
		"data", "metadata", "information", "info", "equipment", "software", "hardware", "firmware", "middleware", "malware", "money", "cash",
		"feedback", "traffic", "music", "evidence", "research", "knowledge", "advice", "furniture", "luggage", "baggage", "merchandise",
		"weather", "staff", "personnel", "wildlife", "police", "cattle", "sheep", "fish", "deer", "moose", "bison", "salmon", "trout", "shrimp",
		"offspring", "aircraft", "spacecraft", "hovercraft", "watercraft", "chassis", "debris", "tennis", "hertz",
		"apis", "kpis", "skus", "cpus", "gpus",
		"people", "children", "men", "women", "taxis", "skis", "menus", "gurus"
	};

	private static readonly HashSet<string> IrregularPlurals = new(Irregular.Values, StringComparer.Ordinal);

	internal static string Of(string name) {
		var of = name.IndexOf("Of", 1, StringComparison.Ordinal);
		if (of > 0 && of + 2 < name.Length && char.IsUpper(name[of + 2]) && !char.IsUpper(name[of - 1]) && !name.Substring(0, of).EndsWith("Out", StringComparison.Ordinal))
			return Of(name.Substring(0, of)) + name.Substring(of);

		var last = name[name.Length - 1];
		if (!char.IsLetter(last))
			return name + "s"; // Category2s: a type of its own, not the second Categories
		if (char.IsUpper(last))
			return name + (last == 'S' ? "es" : "s"); // SKU → SKUs, SMS → SMSes
		if (last == 's' && name.Length > 1 && char.IsUpper(name[name.Length - 2]))
			return name; // SKUs

		var start = name.Length - 1;
		while (start > 0 && !char.IsUpper(name[start]) && char.IsLetter(name[start - 1]))
			start--;
		var word = name.Substring(start);
		var plural = OfWord(word.ToLowerInvariant());
		return name.Substring(0, start) + (char.IsUpper(word[0]) ? char.ToUpperInvariant(plural[0]) + plural.Substring(1) : plural);
	}

	private static string OfWord(string word) {
		if (Irregular.TryGetValue(word, out var irregular))
			return irregular;
		if (Unchanged.Contains(word) || IrregularPlurals.Contains(word))
			return word;
		foreach (var (singular, plural) in IrregularEndings) {
			if (Ends(word, singular) && !(singular == "man" && (RegularMan.Contains(word) || Ends(word, "human"))))
				return word.Substring(0, word.Length - singular.Length) + plural;
			if (Ends(word, plural) && !RegularMen.Contains(word))
				return word;
		}

		if (Ends(word, "s")) {
			if (Ends(word, "ss") || Ends(word, "us") || (word.Length <= 3 && word.IndexOfAny(Vowels) < 0))
				return word + "es"; // address, status, sms; a longer one without a vowel is a plural: pdfs
			return Ends(word, "is") ? word.Substring(0, word.Length - 2) + "es" : word; // analysis; settings, details, news
		}
		if (Ends(word, "x") || Ends(word, "z") || Ends(word, "ch") || Ends(word, "sh"))
			return word + "es";
		if (Ends(word, "y") && word.Length > 1 && "aeiou".IndexOf(word[word.Length - 2]) < 0)
			return word.Substring(0, word.Length - 1) + "ies";
		return word + "s";
	}

	private static readonly char[] Vowels = ['a', 'e', 'i', 'o', 'u', 'y'];

	private static bool Ends(string word, string ending) => word.EndsWith(ending, StringComparison.Ordinal);
}
