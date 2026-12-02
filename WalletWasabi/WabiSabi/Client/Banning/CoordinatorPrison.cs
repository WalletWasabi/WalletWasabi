using System.IO;
using WalletWasabi.Serialization;

namespace WalletWasabi.WabiSabi.Client.Banning;

public class CoordinatorPrison : IDisposable
{
	private readonly string _filePath;
	private readonly Dictionary<Uri, BannedCoordinatorRecord> _bannedCoordinators;
	private readonly Lock _lock = new();

	private CoordinatorPrison(string filePath, Dictionary<Uri, BannedCoordinatorRecord> bannedCoordinators)
	{
		_filePath = filePath;
		_bannedCoordinators = bannedCoordinators;
	}

	public event EventHandler<BannedCoordinatorRecord>? CoordinatorBanned;

	public void Ban(Uri coordinatorUri)
	{
		lock (_lock)
		{
			if (_bannedCoordinators.ContainsKey(coordinatorUri))
			{
				return;
			}

			var record = new BannedCoordinatorRecord(coordinatorUri, DateTimeOffset.UtcNow);
			_bannedCoordinators.Add(coordinatorUri, record);
			ToFileNoLock();

			CoordinatorBanned?.Invoke(this, record);
		}
	}

	public bool IsBanned(Uri coordinatorUri)
	{
		lock (_lock)
		{
			return _bannedCoordinators.ContainsKey(coordinatorUri);
		}
	}

	public IReadOnlyCollection<BannedCoordinatorRecord> GetBannedCoordinators()
	{
		lock (_lock)
		{
			return _bannedCoordinators.Values.ToList();
		}
	}

	public static CoordinatorPrison CreateOrLoadFromFile(string containingDirectory)
	{
		string prisonFilePath = Path.Combine(containingDirectory, "BannedCoordinators.json");
		try
		{
			IoHelpers.EnsureFileExists(prisonFilePath);

			string data = File.ReadAllText(prisonFilePath);
			if (string.IsNullOrWhiteSpace(data))
			{
				Logger.LogDebug("Banned coordinators file is empty.");
				return new(prisonFilePath, []);
			}
			var records = JsonDecoder.FromString(data, Decode.Array(Decode.BannedCoordinatorRecord))
				?? throw new InvalidDataException("Banned coordinators file is corrupted.");

			return new(prisonFilePath, records.ToDictionary(x => x.CoordinatorUri, x => x));
		}
		catch (Exception ex)
		{
			Logger.LogError($"There was an error during loading {nameof(CoordinatorPrison)}. Deleting corrupt file.", ex);
			File.Delete(prisonFilePath);
			return new(prisonFilePath, []);
		}
	}

	private void ToFileNoLock()
	{
		IoHelpers.EnsureFileExists(_filePath);
		var json = JsonEncoder.ToReadableString(_bannedCoordinators.Values, Encode.CoordinatorPrison);
		File.WriteAllText(_filePath, json);
	}

	public void Dispose()
	{
		lock (_lock)
		{
			ToFileNoLock();
		}
	}
}
