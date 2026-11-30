using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace TABMP.Net;

/// <summary>
/// Asks the router to forward the co-op port to this PC (UPnP IGD), so friends on the internet can join without the
/// player forwarding it by hand. Finds the router with SSDP and talks to it over SOAP; if that finds none, tries
/// Windows' own UPnP client (the HNetCfg.NATUPnP COM object). The mapping is removed when the game exits.
/// </summary>
public static class Upnp
{
	/// <summary>What happened, in words for the launcher / overlay.</summary>
	public static volatile string Status = "";

	public static volatile bool Done;

	/// <summary>Every port was opened and the router's internet address is public (a second NAT in front would make it useless).</summary>
	public static volatile bool Ok;

	public static string ExternalIp;

	/// <summary>The router's control URL and WAN service type, and this PC's address as the router sees it.</summary>
	private static string _control;

	private static string _service;

	private static string _localIp;

	private static readonly List<int> _mapped = new List<int>();

	private const string Description = "They Are Billions Multiplayer";

	private static object _comCollection;

	/// <summary>Opens the ports in the background; <see cref="Done"/> / <see cref="Status"/> tell how it went.</summary>
	public static void OpenAsync(params int[] ports)
	{
		Done = false;
		Ok = false;
		Status = "asking the router (UPnP)...";
		Thread thread = new Thread((ThreadStart)delegate
		{
			try
			{
				Open(ports);
			}
			catch (Exception ex)
			{
				Status = "UPnP failed: " + ex.Message;
				Log.Warn("UPnP: " + ex);
			}
			finally
			{
				Done = true;
			}
		});
		thread.IsBackground = true;
		thread.Name = "TABMP UPnP";
		thread.Start();
	}

	private static void Open(int[] ports)
	{
		if (!Discover())
		{
			if (!ComOpen(ports))
			{
				Status = "no UPnP router found (UPnP may be off on the router) - forward the ports by hand";
				Log.Info("UPnP: " + Status);
			}
			return;
		}
		List<int> list = new List<int>();
		string text = null;
		foreach (int num in ports)
		{
			// A permanent mapping first; some routers only accept leases (error 718 = the port is taken by another device).
			string text2 = Map(num, 0);
			if (text2 != null && !text2.Contains("718"))
			{
				text2 = Map(num, 3600) ?? null;
			}
			if (text2 == null)
			{
				list.Add(num);
				lock (_mapped)
				{
					_mapped.Add(num);
				}
			}
			else
			{
				text = (text2.Contains("718") ? $"port {num} is already forwarded to another device" : text2);
			}
		}
		ExternalIp = GetExternalIp();
		bool flag = ExternalIp != null && IsPrivate(ExternalIp);
		Ok = list.Count == ports.Length && !flag;
		Status = ((list.Count == 0) ? ("the router refused: " + text) : (flag ? ("ports opened on the router, but its internet address " + ExternalIp + " is private (another router or the provider's NAT is in front) - players outside can't reach you this way") : ((list.Count < ports.Length) ? ("opened port " + string.Join(", ", list) + " only: " + text) : ("router ports " + string.Join(" and ", list) + " opened (UPnP)" + ((ExternalIp != null) ? (" - internet address " + ExternalIp) : "")))));
		Log.Info("UPnP: " + Status + " (router " + _control + ", this PC " + _localIp + ")");
	}

	private static object Call(object o, string name, params object[] a)
	{
		return o.GetType().InvokeMember(name, BindingFlags.InvokeMethod, null, o, a);
	}

	private static object GetP(object o, string name)
	{
		return o.GetType().InvokeMember(name, BindingFlags.GetProperty, null, o, null);
	}

	/// <summary>The fallback through Windows' UPnP client (late binding to the COM object).</summary>
	private static bool ComOpen(int[] ports)
	{
		try
		{
			Type typeFromProgID = Type.GetTypeFromProgID("HNetCfg.NATUPnP");
			if (typeFromProgID == null)
			{
				return false;
			}
			object p = GetP(Activator.CreateInstance(typeFromProgID), "StaticPortMappingCollection");
			if (p == null)
			{
				Log.Info("UPnP: Windows' UPnP client found no router either");
				return false;
			}
			string text = null;
			NetworkInterface[] allNetworkInterfaces = NetworkInterface.GetAllNetworkInterfaces();
			foreach (NetworkInterface networkInterface in allNetworkInterfaces)
			{
				if (networkInterface.OperationalStatus != OperationalStatus.Up)
				{
					continue;
				}
				IPInterfaceProperties iPProperties = networkInterface.GetIPProperties();
				if (iPProperties.GatewayAddresses.Any((GatewayIPAddressInformation g) => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)))
				{
					text = iPProperties.UnicastAddresses.FirstOrDefault((UnicastIPAddressInformation u) => u.Address.AddressFamily == AddressFamily.InterNetwork)?.Address.ToString();
					if (text != null)
					{
						break;
					}
				}
			}
			if (text == null)
			{
				return false;
			}
			List<int> list = new List<int>();
			foreach (int num in ports)
			{
				try
				{
					try
					{
						Call(p, "Remove", num, "TCP");
					}
					catch
					{
					}
					Call(p, "Add", num, "TCP", num, text, true, "They Are Billions Multiplayer");
					list.Add(num);
				}
				catch (Exception ex)
				{
					Log.Info($"UPnP (Windows): port {num}: {(ex.InnerException ?? ex).Message}");
				}
			}
			if (list.Count == 0)
			{
				return false;
			}
			_comCollection = p;
			_localIp = text;
			lock (_mapped)
			{
				_mapped.AddRange(list);
			}
			Ok = list.Count == ports.Length;
			Status = "router ports " + string.Join(" and ", list) + " opened (UPnP, through Windows)";
			Log.Info("UPnP: " + Status + " (this PC " + text + ")");
			return true;
		}
		catch (Exception ex2)
		{
			Log.Info("UPnP (Windows): " + (ex2.InnerException ?? ex2).Message);
			return false;
		}
	}

	/// <summary>Removes the mappings this game made.</summary>
	public static void Close()
	{
		int[] array;
		lock (_mapped)
		{
			array = _mapped.ToArray();
			_mapped.Clear();
		}
		if (_comCollection != null)
		{
			int[] array2 = array;
			foreach (int num in array2)
			{
				try
				{
					Call(_comCollection, "Remove", num, "TCP");
					Log.Info($"UPnP: port {num} closed on the router");
				}
				catch
				{
				}
			}
		}
		else
		{
			int[] array2 = array;
			foreach (int num2 in array2)
			{
				(bool, string) tuple = Soap("DeletePortMapping", $"<NewRemoteHost></NewRemoteHost><NewExternalPort>{num2}</NewExternalPort><NewProtocol>TCP</NewProtocol>", 1500);
				Log.Info(string.Format("UPnP: port {0} {1}", num2, tuple.Item1 ? "closed on the router" : ("couldn't be closed: " + tuple.Item2)));
			}
		}
	}

	/// <summary>Finds the router: an SSDP search from each network adapter with a gateway, then its description for the WAN connection service.</summary>
	private static bool Discover()
	{
		List<(IPAddress, IPAddress, string)> list = new List<(IPAddress, IPAddress, string)>();
		try
		{
			NetworkInterface[] allNetworkInterfaces = NetworkInterface.GetAllNetworkInterfaces();
			foreach (NetworkInterface networkInterface in allNetworkInterfaces)
			{
				if (networkInterface.OperationalStatus != OperationalStatus.Up || networkInterface.NetworkInterfaceType == NetworkInterfaceType.Loopback)
				{
					continue;
				}
				IPInterfaceProperties iPProperties = networkInterface.GetIPProperties();
				IPAddress iPAddress = iPProperties.GatewayAddresses.Select((GatewayIPAddressInformation g) => g.Address).FirstOrDefault((IPAddress a) => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any));
				if (iPAddress == null)
				{
					continue;
				}
				foreach (UnicastIPAddressInformation item2 in iPProperties.UnicastAddresses.Where((UnicastIPAddressInformation u) => u.Address.AddressFamily == AddressFamily.InterNetwork))
				{
					list.Add((item2.Address, iPAddress, networkInterface.Name));
				}
			}
		}
		catch (Exception ex)
		{
			Log.Info("UPnP: listing the network adapters failed: " + ex.Message);
		}
		Log.Info("UPnP: searching on " + ((list.Count == 0) ? "the default adapter" : string.Join("; ", list.Select<(IPAddress, IPAddress, string), string>(((IPAddress local, IPAddress gw, string name) n) => $"{n.name} {n.local} (gateway {n.gw})"))));
		if (list.Count == 0)
		{
			list.Add((IPAddress.Any, null, "default"));
		}
		List<(string, IPAddress)> list2 = new List<(string, IPAddress)>();
		List<(UdpClient, IPAddress)> list3 = new List<(UdpClient, IPAddress)>();
		try
		{
			string[] array = new string[5] { "urn:schemas-upnp-org:device:InternetGatewayDevice:1", "urn:schemas-upnp-org:service:WANIPConnection:1", "urn:schemas-upnp-org:service:WANIPConnection:2", "urn:schemas-upnp-org:service:WANPPPConnection:1", "upnp:rootdevice" };
			foreach (var item3 in list)
			{
				try
				{
					UdpClient udpClient = new UdpClient(new IPEndPoint(item3.Item1, 0));
					udpClient.Client.ReceiveTimeout = 250;
					list3.Add((udpClient, item3.Item1));
					string[] array2 = array;
					foreach (string text in array2)
					{
						byte[] bytes = Encoding.ASCII.GetBytes("M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nST: " + text + "\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\n\r\n");
						if (item3.Item2 != null)
						{
							udpClient.Send(bytes, bytes.Length, new IPEndPoint(item3.Item2, 1900));
						}
						try
						{
							udpClient.Send(bytes, bytes.Length, new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900));
						}
						catch
						{
						}
					}
				}
				catch (Exception ex2)
				{
					Log.Info($"UPnP: searching on {item3.Item3} {item3.Item1} failed: {ex2.Message}");
				}
			}
			DateTime dateTime = DateTime.UtcNow.AddSeconds(3.0);
			while (DateTime.UtcNow < dateTime)
			{
				foreach (var (udpClient2, item) in list3)
				{
					try
					{
						while (udpClient2.Available > 0)
						{
							IPEndPoint remoteEP = new IPEndPoint(IPAddress.Any, 0);
							string @string = Encoding.ASCII.GetString(udpClient2.Receive(ref remoteEP));
							Match i = Regex.Match(@string, "^LOCATION:\\s*(\\S+)", RegexOptions.IgnoreCase | RegexOptions.Multiline);
							if (i.Success && !list2.Any<(string, IPAddress)>(((string location, IPAddress local) f) => f.location == i.Groups[1].Value))
							{
								list2.Add((i.Groups[1].Value, item));
								Log.Info($"UPnP: {remoteEP.Address} answered: {i.Groups[1].Value}");
							}
						}
					}
					catch
					{
					}
				}
				if (list2.Count > 0 && DateTime.UtcNow > dateTime.AddSeconds(-2.0))
				{
					break;
				}
				Thread.Sleep(50);
			}
		}
		finally
		{
			foreach (var item4 in list3)
			{
				try
				{
					item4.Item1.Close();
				}
				catch
				{
				}
			}
		}
		if (list2.Count == 0)
		{
			Log.Info("UPnP: no device answered the search");
		}
		foreach (var (text2, iPAddress2) in list2)
		{
			try
			{
				string text3 = Http("GET", text2, null, null, 3000).body ?? "";
				string[] array2 = new string[3] { "urn:schemas-upnp-org:service:WANIPConnection:2", "urn:schemas-upnp-org:service:WANIPConnection:1", "urn:schemas-upnp-org:service:WANPPPConnection:1" };
				foreach (string text4 in array2)
				{
					int num = text3.IndexOf("<serviceType>" + text4 + "</serviceType>", StringComparison.OrdinalIgnoreCase);
					if (num < 0)
					{
						continue;
					}
					Match match = Regex.Match(text3.Substring(num), "<controlURL>\\s*([^<]+?)\\s*</controlURL>", RegexOptions.IgnoreCase);
					if (match.Success)
					{
						Uri baseUri = new Uri(text2);
						Match match2 = Regex.Match(text3, "<URLBase>\\s*([^<]+?)\\s*</URLBase>", RegexOptions.IgnoreCase);
						if (match2.Success && Uri.TryCreate(match2.Groups[1].Value, UriKind.Absolute, out var result))
						{
							baseUri = result;
						}
						_control = new Uri(baseUri, match.Groups[1].Value).ToString();
						_service = text4;
						_localIp = ((iPAddress2 != null && !iPAddress2.Equals(IPAddress.Any)) ? iPAddress2.ToString() : LocalIpTowards(new Uri(text2).Host));
						Log.Info("UPnP: router control " + _control + " (" + text4 + ")");
						return true;
					}
				}
				Log.Info("UPnP: " + text2 + " has no internet gateway service");
			}
			catch (Exception ex3)
			{
				Log.Info("UPnP: " + text2 + ": " + ex3.Message);
			}
		}
		return false;
	}

	/// <summary>This PC's address on the route to <paramref name="host"/> (a connected UDP socket sends nothing).</summary>
	private static string LocalIpTowards(string host)
	{
		using UdpClient udpClient = new UdpClient();
		udpClient.Connect(host, 1900);
		return ((IPEndPoint)udpClient.Client.LocalEndPoint).Address.ToString();
	}

	/// <summary>AddPortMapping (TCP, same port outside and in). Null on success, else the error.</summary>
	private static string Map(int port, int lease)
	{
		(bool, string) tuple = Soap("AddPortMapping", "<NewRemoteHost></NewRemoteHost>" + $"<NewExternalPort>{port}</NewExternalPort><NewProtocol>TCP</NewProtocol><NewInternalPort>{port}</NewInternalPort>" + "<NewInternalClient>" + _localIp + "</NewInternalClient><NewEnabled>1</NewEnabled>" + string.Format("<NewPortMappingDescription>{0}</NewPortMappingDescription><NewLeaseDuration>{1}</NewLeaseDuration>", "They Are Billions Multiplayer", lease), 4000);
		if (tuple.Item1)
		{
			return null;
		}
		Match match = Regex.Match(tuple.Item2 ?? "", "<errorCode>(\\d+)</errorCode>");
		if (!match.Success)
		{
			return tuple.Item2;
		}
		return "UPnP error " + match.Groups[1].Value;
	}

	private static string GetExternalIp()
	{
		(bool ok, string body) tuple = Soap("GetExternalIPAddress", "", 3000);
		Match match = Regex.Match(tuple.body ?? "", "<NewExternalIPAddress>\\s*([0-9.]+)\\s*</NewExternalIPAddress>");
		if (!tuple.ok || !match.Success)
		{
			return null;
		}
		return match.Groups[1].Value;
	}

	/// <summary>A private or carrier-grade NAT address (10/8, 172.16/12, 192.168/16, 100.64/10) - not reachable from the internet.</summary>
	public static bool IsPrivate(string ip)
	{
		if (!IPAddress.TryParse(ip, out var address))
		{
			return false;
		}
		byte[] addressBytes = address.GetAddressBytes();
		if (addressBytes[0] != 10 && (addressBytes[0] != 172 || addressBytes[1] < 16 || addressBytes[1] > 31) && (addressBytes[0] != 192 || addressBytes[1] != 168) && (addressBytes[0] != 100 || addressBytes[1] < 64 || addressBytes[1] > 127))
		{
			return addressBytes[0] == 0;
		}
		return true;
	}

	/// <summary>Calls a WAN connection action on the router.</summary>
	private static (bool ok, string body) Soap(string action, string args, int timeoutMs)
	{
		if (_control == null)
		{
			return (ok: false, body: "no router");
		}
		string body = "<?xml version=\"1.0\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\"><s:Body><u:" + action + " xmlns:u=\"" + _service + "\">" + args + "</u:" + action + "></s:Body></s:Envelope>";
		return Http("POST", _control, body, "\"" + _service + "#" + action + "\"", timeoutMs);
	}

	private static (bool ok, string body) Http(string method, string url, string body, string soapAction, int timeoutMs)
	{
		HttpWebRequest httpWebRequest = (HttpWebRequest)WebRequest.Create(url);
		httpWebRequest.Method = method;
		httpWebRequest.Timeout = timeoutMs;
		httpWebRequest.ReadWriteTimeout = timeoutMs;
		httpWebRequest.Proxy = null;
		httpWebRequest.KeepAlive = false;
		if (soapAction != null)
		{
			httpWebRequest.Headers.Add("SOAPACTION", soapAction);
		}
		if (body != null)
		{
			byte[] bytes = Encoding.UTF8.GetBytes(body);
			httpWebRequest.ContentType = "text/xml; charset=\"utf-8\"";
			httpWebRequest.ContentLength = bytes.Length;
			using Stream stream = httpWebRequest.GetRequestStream();
			stream.Write(bytes, 0, bytes.Length);
		}
		try
		{
			using HttpWebResponse httpWebResponse = (HttpWebResponse)httpWebRequest.GetResponse();
			using StreamReader streamReader = new StreamReader(httpWebResponse.GetResponseStream());
			return (ok: true, body: Limit(streamReader.ReadToEnd()));
		}
		catch (WebException ex) when (ex.Response != null)
		{
			using StreamReader streamReader2 = new StreamReader(ex.Response.GetResponseStream());
			return (ok: false, body: Limit(streamReader2.ReadToEnd()));
		}
		catch (Exception ex2)
		{
			return (ok: false, body: ex2.Message);
		}
	}

	private static string Limit(string s)
	{
		if (s == null || s.Length <= 262144)
		{
			return s;
		}
		return s.Substring(0, 262144);
	}
}
