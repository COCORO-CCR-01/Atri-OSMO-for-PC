# 相机调试小工具

Osmo 相机其实是一台跑 Linux 的 DM368 设备（固件 2.14.9.42），默认开了：

| 服务 | 端口 | 账号 |
|------|------|------|
| telnet（root shell） | 20 | `root` / `123456` |
| FTP（匿名，可写） | 21 | `anonymous` / 空 |

`camera_shell.py` 用 telnet 登录并执行命令：

```bat
py -3.12 camera_shell.py "uname -a" "ps" "netstat -ulnp"
```

注意：

* 这些是**只读排查**用的。不要在相机上改文件、删东西，除非你清楚后果
  （`/opt/dji/bin/startb` 决定开机怎么启动编码器）。
* 相机重启后这些服务会重新启动，不会因为登录过而被改。
* 想抓包/看端口直接 `netstat`、`cat /proc/net/udp` 即可。
