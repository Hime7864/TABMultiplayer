namespace TABMP;

/// <summary>
/// One supported build of the game (GOG or Steam). The game's code is obfuscated differently per build, so each build
/// has its own name map (decompiled name to runtime name, see <see cref="TABMP.Game.G"/>) and its own embedded-assembly
/// loader to hook.
/// </summary>
public sealed class GameBuild
{
	public readonly string Name;

	public readonly string Id;

	/// <summary>md5 of TheyAreBillions.exe - how the build is recognised.</summary>
	public readonly string Md5;

	/// <summary>The embedded resource with this build's name map (.tsv).</summary>
	public readonly string NameMap;

	/// <summary>The (obfuscated) type in the exe that loads its embedded, encrypted assemblies (DXVision etc.).</summary>
	public readonly string LoaderType;

	/// <summary>That loader's decrypt method; the mod hooks it to hand out its own engine instead.</summary>
	public readonly string DecryptMethod;

	/// <summary>The engine assemblies embedded in the exe and the resource each is stored under.</summary>
	public readonly (string name, string resource)[] Assemblies;

	public bool IsSteam => Id == "steam";

	public GameBuild(string name, string id, string md5, string nameMap, string loaderType, string decryptMethod, (string, string)[] assemblies)
	{
		Name = name;
		Id = id;
		Md5 = md5;
		NameMap = nameMap;
		LoaderType = loaderType;
		DecryptMethod = decryptMethod;
		Assemblies = assemblies;
	}

	public override string ToString()
	{
		return Name;
	}
}
