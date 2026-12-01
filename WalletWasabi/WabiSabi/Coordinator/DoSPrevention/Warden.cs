using Microsoft.Extensions.Hosting;
using System.IO;
using System.Threading.Channels;

namespace WalletWasabi.WabiSabi.Coordinator.DoSPrevention;

public class Warden : BackgroundService
{
	public Warden(string prisonFilePath)
	{
		_prisonFilePath = prisonFilePath;
		_offendersToSaveChannel = Channel.CreateUnbounded<Offender>();

		Prison = DeserializePrison(_prisonFilePath, _offendersToSaveChannel.Writer);
	}

	public Prison Prison { get; }

	private readonly string _prisonFilePath;

	private readonly Channel<Offender> _offendersToSaveChannel;

	private static Prison DeserializePrison(string prisonFilePath, ChannelWriter<Offender> channelWriter)
	{
		IoHelpers.EnsureContainingDirectoryExists(prisonFilePath);
		var offenders = new List<Offender>();
		if (File.Exists(prisonFilePath))
		{
			foreach (var line in File.ReadAllLines(prisonFilePath))
			{
				try
				{
					offenders.Add(Offender.FromStringLine(line));
				}
				catch (Exception ex)
				{
					Logger.LogWarning($"Skipped an unreadable line in '{prisonFilePath}': {ex.Message}");
				}
			}
		}

		return new Prison(offenders, channelWriter);
	}

	protected override async Task ExecuteAsync(CancellationToken cancellationToken)
	{
		try
		{
			while (!cancellationToken.IsCancellationRequested)
			{
				await foreach (var inmate in _offendersToSaveChannel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
				{
					await File.AppendAllLinesAsync(_prisonFilePath, [inmate.ToStringLine()], CancellationToken.None).ConfigureAwait(false);
				}
			}
		}
		catch (OperationCanceledException)
		{
			Logger.LogInfo("Warden was requested to stop.");
		}
		catch (Exception ex)
		{
			Logger.LogError(ex);
			throw;
		}
	}

	public override Task StopAsync(CancellationToken cancellationToken)
	{
		_offendersToSaveChannel.Writer.Complete();
		return base.StopAsync(cancellationToken);
	}
}
