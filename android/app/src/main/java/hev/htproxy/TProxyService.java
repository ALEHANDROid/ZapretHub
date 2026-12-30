package hev.htproxy;

/**
 * Official JNI binding for heiher/hev-socks5-tunnel (MIT License).
 * Must stay in exact package/class hev.htproxy.TProxyService to match native RegisterNatives.
 */
public final class TProxyService {
    private TProxyService() {
    }

    static {
        System.loadLibrary("hev-socks5-tunnel");
    }

    public static native boolean TProxyStartService(String config_path, int fd);

    public static native boolean TProxyStopService();

    public static native boolean TProxyIsRunning();

    public static native long[] TProxyGetStats();
}
