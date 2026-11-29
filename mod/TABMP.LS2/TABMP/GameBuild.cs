namespace TABMP;

public sealed class GameBuild
{
	public readonly string Name;

	public readonly string Id;

	public readonly string Md5;

	public readonly string NameMap;

	public readonly string LoaderType;

	public readonly string DecryptMethod;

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
