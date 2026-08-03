using System.ComponentModel.DataAnnotations;

namespace FmiSrl.FtpServer.Server;

/// <summary>
/// Provides configuration options for the FTP server.
/// </summary>
public class FtpServerConfigurationOptions
{
    /// <summary>
    /// Gets or sets the IP address the FTP server listens on.
    /// </summary>
    /// <value>The listening IP address as a <see cref="string"/>. Defaults to "0.0.0.0".</value>
    [Required]
    public string ListeningIp { get; set; } = "0.0.0.0";

    /// <summary>
    /// Gets or sets the port number the FTP server listens on for control connections.
    /// </summary>
    /// <value>The FTP port as an <see cref="int"/>. Defaults to 21.</value>
    [Range(1, 65535)]
    public int FtpPort { get; set; } = 21;

    /// <summary>
    /// Gets or sets the minimum port number in the range for passive data connections.
    /// </summary>
    /// <value>
    /// The minimum passive port as an <see cref="int"/>. Defaults to 50000. Set it to 0 to use no
    /// range at all and let the operating system assign an ephemeral port per data connection,
    /// which is only appropriate when no firewall or NAT rule constrains the passive ports.
    /// </value>
    /// <remarks>
    /// Size the range for the peak number of concurrent transfers, with headroom: each finished
    /// download keeps its port in <c>TIME_WAIT</c> for a while afterwards. The server logs a
    /// warning and falls back to an ephemeral port whenever the range runs dry.
    /// </remarks>
    [Range(0, 65535)]
    public int PasvMinPort { get; set; } = 50000;

    /// <summary>
    /// Gets or sets the maximum port number in the range for passive data connections.
    /// </summary>
    /// <value>The maximum passive port as an <see cref="int"/>. Defaults to 50100. Must not be lower than <see cref="PasvMinPort"/>.</value>
    [Range(0, 65535)]
    public int PasvMaxPort { get; set; } = 50100;

    /// <summary>
    /// Gets or sets how long a passive listener waits for the client's data connection before the
    /// port is reclaimed.
    /// </summary>
    /// <value>
    /// The wait as a <see cref="TimeSpan"/>. Defaults to two minutes. Set it to
    /// <see cref="Timeout.InfiniteTimeSpan"/> to wait indefinitely, which risks draining the
    /// passive range whenever clients issue PASV and then abandon the transfer.
    /// </value>
    /// <remarks>
    /// The timer only covers the wait for the client to dial in; it is disarmed once the data
    /// connection is accepted and therefore never cuts a slow transfer short.
    /// </remarks>
    public TimeSpan PasvIdleTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Gets or sets the name of the FTP server presented in the welcome message.
    /// </summary>
    /// <value>The server name as a <see cref="string"/>. Defaults to "FMI FTP Server".</value>
    public string ServerName { get; set; } = "FMI FTP Server";
}
