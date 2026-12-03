# DJI Osmo 一代 —— Windows 实时取景

在大疆 Osmo（第一代，Zenmuse X3/X5 相机）上，通过 Wi-Fi 在 Windows 电脑上
实时获取并显示 720p H.264 视频流。大疆官方没有提供 PC 端软件，这里是按相机
自己的协议重新实现的接收端。

![screenshot](osmo_stream/docs/screenshot.png)

## 快速开始

1. 电脑连上 Osmo 的 Wi-Fi（SSID 形如 `OSMO_1ac125`，默认密码 `12341234`）。
2. 安装依赖（需要 Python 3.12）：

   ```bat
   py -3.12 -m pip install -r requirements.txt
   ```

3. 运行：

   ```bat
   run.bat
   ```

   或

   ```bat
   py -3.12 osmo_view.py
   ```

窗口快捷键：

| 按键 | 作用 |
|------|------|
| `q` / `Esc` | 退出 |
| `s` | 截图 |
| `r` | 开始 / 停止录制 |
| `f` | 全屏 |
| `↑` `↓` | 云台抬头 / 低头（默认 5°/次） |
| `←` `→` | 云台左转 / 右转（默认 5°/次） |
| `c` / 空格 | 云台回中 |

云台实时角度显示在窗口右上角（`GIMBAL yaw / pitch`，`->` 后面是目标角）。


## 它是怎么工作的

相机（`192.168.1.3`，Osmo 手柄是 `192.168.1.2`）上跑着一个小型 Linux，
在网络里开了两个服务：

| 端口 | 协议 | 用途 |
|------|------|------|
| TCP 2001 | DUML（大疆私有命令协议，`0x55` 开头） | 控制通道 |
| UDP 9000 | UDT（UDP 上的可靠传输） | H.264 视频流（Annex-B，1280x720@30，约 2–3 Mbit/s） |

直接连 UDP 9000 会被立刻断开，因为相机做了 **MAC 白名单**校验：
`encode_wifi` 在 accept 之后执行

```
arp -a | grep <客户端IP> | grep <已登记MAC>
```

匹配不上就打印 `Illegal connection request!!` 并关闭连接。已登记的 MAC 由
DUML 命令 `cmdset 0x07 / cmdid 0x11` 写入。

还有第二个坑：直播流默认是“无限 GOP”，**没有 IDR 关键帧**，解码器无法起播。
改动编码码率会让编码器重新初始化并立刻产生一个 IDR，所以启动流程是：

```
1. TCP 2001  ->  set remote MAC   (0x07/0x11，6 字节 MAC)
2. UDP 9000  ->  UDT 连接，开始收流
3. TCP 2001  ->  set bitrate      (0x08/0x11，u32 小端)
                  值必须与相机当前值不同，才会触发 IDR
```

`osmo_view.py` 会自动检测本机与相机通信所用网卡的 MAC，自动登记，并在
`2999999` / `3000000` 之间切换码率来“点名”关键帧（两者只差 1 bit/s，对画质
没有影响）。程序退出时会把码率恢复成 `3000000`。

DUML 的 CRC8/CRC16 表是从相机固件 `/opt/dji/lib/libcommon.so` 里提取的
（`DjiCrc8Table` / `wCRC_Table`），所以校验和与固件完全一致，相关代码在
`duml.py`。

### 已确认的 DUML 命令（来自 `encode_wifi` 的命令表）

| cmdset | cmdid | 含义 |
|--------|-------|------|
| 0x00 | 0x01 | 取版本 |
| 0x07 | 0x11 | 登记客户端 MAC（视频白名单） |
| 0x08 | 0x03 | Ctrl_Set（TLV） |
| 0x08 | 0x11 | 设置码率（值变化会强制 IDR） |
| 0x08 | 0x12 | 读码率 |
| 0x09 | 0x03 | 取状态 |

## 云台控制

除了相机的 TCP 2001，Osmo **手柄**（`192.168.1.2`）还在 **TCP 5678** 上直接跑
DUML 总线：连上去就会收到全总线遥测（云台、手柄摇杆、按键、电池……），也可以
往里发命令。云台两个关键命令（命令集 `0x04`）：

| cmdid | 名称 | 载荷 |
|-------|------|------|
| 0x05 | Gimbal Params（**推送**） | `int16 pitch, int16 roll, int16 yaw`（0.1°，后面还有模式/限位等字段） |
| 0x0A | Gimbal Ext Ctrl Degree | `int16 yaw, int16 roll, int16 pitch, int16 保留, uint8 flags(0x01), uint8 保留` |

角度是**绝对角**：`(0,0,0)` 回中，`(0,0,200)` 抬头 20°，`(200,0,0)` 左转 20°。
俯仰由云台自己限位（约 -90°…+47°），程序里也做了钳制。滚转轴在这台机器上不响应
（Osmo 的横滚是自动找平的）。

`osmo_view.py` 用 `--gimbal-step` 控制每次按键的角度，`--no-gimbal` 可以完全
不碰手柄；手柄连不上时视频照常工作，只是没有云台控制。


## 全参数控制面板（osmo_panel.py）

`osmo_view.py` 是轻量取景器；`osmo_panel.py` 是仿 DJI GO 的控制面板：
左边实时画面，右边把所有参数都摊开。

```bat
py -3.12 osmo_panel.py
py -3.12 osmo_panel.py --ae     # 启动就打开软件自动曝光
```

![控制面板](osmo_stream/docs/panel.png)

| 标签页 | 内容 |
|--------|------|
| 曝光 | 曝光模式（自动/手动）、EV 补偿、ISO、快门、光圈（只读）、测光、**软件自动曝光** |
| 图像 | 白平衡、锐度、对比度、饱和度、色调、AF/MF |
| 拍摄 | 工作模式、拍照、录像、照片格式/质量、视频质量/格式、抗闪烁 |
| 云台 | 方向按钮、步长、回中、实时姿态 |
| 原始命令 | 任意 cmdset/cmdid/hex 载荷直接发送，带日志 |

### 这台机器的相机 AE 是坏的

实测：自动曝光时画面 luma ≈ 1（几乎全黑），手动 ISO 3200 + 1s 快门能到 19。
所以面板里做了 **软件自动曝光**：每 0.9 秒统计一次画面平均亮度，在自己的
ISO/快门阶梯上加减一档，把亮度拉回 60–150。勾选后相机切到手动模式，由程序
闭环控制。

### 相机参数命令（cmdset 0x02，实测有效）

| cmd | 功能 | 载荷 |
|-----|------|------|
| 0x01 | 拍照 | 1 字节 |
| 0x02 | 录像开始/停止 | 1 / 0 |
| 0x10 | 工作模式 | 0 拍照 / 1 录像 / 2 回放 |
| 0x1E | 曝光模式 | 0 自动 / 1 手动 |
| 0x22 | 测光模式 | 0/1/2 |
| 0x24 | 对焦模式 | 0 AF / 1 MF |
| 0x26 | 光圈 | 1 字节（X3 定焦，无效） |
| 0x28 | 快门 | 索引 0–11（1/1000 … 2s） |
| 0x2A | ISO | 3=100 4=200 5=400 6=800 7=1600 8=3200 |
| 0x2C | 白平衡 | 0 自动 / 1 晴天 / … |
| 0x2E | EV 补偿 | 有符号 0.1EV |
| 0x38/0x3A/0x3C/0x3E | 锐度 / 对比度 / 饱和度 / 色调 | 0–6 |

### 光圈和 AF（X5）

* **光圈**：Zenmuse X5 是可换镜头，光圈可调，命令是 `0x02/0x26`，载荷是
  f 值 ×10（`28` = f/2.8）。面板「曝光」页的光圈下拉框会发这个命令。
  X3（定焦 f/2.8）上该命令无效。
* **对焦**：X5 + 自动对焦镜头才有 AF/MF（`0x24`，0 AF / 1 MF）；手动镜头
  或 X3 上镜头不会动。

### TF / SD 卡状态

命令 `0x02/0x71`（SDcard Info Get）。面板「拍摄」页有「读 TF 卡状态」按钮，
会显示 `正常 / 无卡 / 未格式化 / 写保护 / 已满 …`（按 DJI 的
CAMERA_STATE_INFO_SD_CARD_STATE 枚举解码）。没插卡时应显示「无卡」。

### 连不上时先看这几件事

1. 电脑代理软件（Clash/Meta 的 TUN 模式）会把 `192.168.1.0/24` 也劫持走，
   源地址变成 `198.18.0.1`，相机的 MAC 白名单就过不了。程序现在会把套接字
   绑定到 WLAN 的 `192.168.1.x`，绕过这个问题。
2. 相机模块（`192.168.1.3`）在 DUML 总线上有心跳、但 ping 不通，说明它的
   USB 网口挂了；远程唤醒/重启拉不回来，**断电重启 Osmo** 即可。
3. 视频流断了重连后仍黑屏，先按 `c` 回中云台，再手动给 ISO/快门。

## 命令行

```
py -3.12 osmo_view.py [选项]

  --camera IP        相机地址，默认 192.168.1.3（可试 192.168.1.2）
  --record           启动即开始录制（recordings/*.h264，退出时转成 *.mp4）
  --out FILE         录制到指定文件
  --no-window        无窗口模式，只解码/录制
  --duration N       运行 N 秒后自动退出
  --relay-port N     额外把裸 H.264 暴露在 127.0.0.1:N（tcp://）
  --no-mp4           退出时不转 mp4
  --mac MAC          手动指定要登记的 MAC（默认自动检测）
  --handle IP        手柄地址，默认 192.168.1.2（云台 DUML 总线）
  --gimbal-port N    手柄 DUML 端口，默认 5678
  --gimbal-step DEG  方向键每次转动角度，默认 5
  --no-gimbal        不连接手柄、不控制云台
```

`--relay-port` 可以让别的程序同时拿到同一路流，例如：

```bat
py -3.12 osmo_view.py --relay-port 17777
ffplay -f h264 tcp://127.0.0.1:17777
```

也可以在自己的 Python/OpenCV 程序里读：

```python
import cv2
cap = cv2.VideoCapture("tcp://127.0.0.1:17777")   # 或配合 ffmpeg 解码
```

## 目录结构

```
osmo_stream/
├─ osmo_view.py        轻量取景器：登记 MAC、点名关键帧、解码、显示、录制、云台
├─ osmo_panel.py       全参数控制面板（tkinter，仿 DJI GO）
├─ camera.py           手柄 DUML 总线：相机参数 + 云台（192.168.1.2:5678）
├─ gimbal.py           云台控制（osmo_view 用）
├─ duml.py             DUML 协议编解码（含从固件提取的 CRC 表）
├─ osmo_probe.py       命令行自检：验证整条链路并统计码流
├─ bin/udt_cam.exe     UDT 接收器（C++，内置 UDT4；把流中转到本地 TCP）
├─ src/udt_cam.cpp     接收器源码
├─ vendor/udt4_src/    UDT 4.11 源码（BSD 许可）
├─ tools/              相机调试小工具（telnet shell）
├─ build.ps1           用 zig 重新编译 udt_cam.exe
└─ requirements.txt
```

工作区里还有：

* `research/camera-firmware/` —— 从相机里抓下来的固件文件
  （`encode_wifi`、`libcommon.so`、启动脚本），协议就是从这里逆出来的，
  保留下来方便以后查。
* `djigo/` —— 大疆 DJI GO 3.1.83 的 APK 解包内容（原始素材）。


## 常见问题

**连不上 / 提示 cannot reach 192.168.1.3:2001**
- 确认连的是 `OSMO_xxxx` 这个 Wi-Fi，`ipconfig` 里应该有 `192.168.1.x`。
- 相机 IP 一般是 `192.168.1.3`，少数固件在手柄上（`192.168.1.2`），用
  `--camera 192.168.1.2` 试。
- 如果之前手机 App 正连着相机，先断开手机 Wi-Fi。

**窗口一直是黑屏 / 一直显示 waiting for key frame**
- 程序会自动换码率触发关键帧；如果还是不行，按 `Ctrl+C` 重跑一次。
- 相机重启后第一次连接通常会慢 1–2 秒。

**画面卡顿或花屏**
- Wi-Fi 信号弱时会丢包，UDT 会重传但延迟会变大；靠近相机、避开 2.4G 拥塞。
- 录制文件里的花屏是丢包造成的，重新连一次即可。

**退出后相机有没有被改坏？**
- 只会改写 `/opt/dji/bin/startb` 里的 `-b` 参数（±1 bit/s），退出时恢复为
  `3000000`；重启相机也会回到文件里的值。
- 登记的 MAC 是临时的，DJI GO 下次连接会自己重新登记。
- 程序对所有相机操作都是“读取/恢复”，不会改固件、不会清参数。

## 免责声明

仅用于让自己合法拥有的设备在 PC 上取景。协议细节来自设备固件与公开资料，
按现状提供，不保证适用于所有固件版本。

## 2026-12 协议修正（实抓 DJI GO，已实测）

之前按社区资料猜的载荷长度有误，以下格式通过 root + Frida hook DJI GO 的 socket 写入实抓，并在 X5 上逐项验证：

| 命令 | 正确载荷 | 实测 |
|------|---------|------|
| 光圈 `0x02/0x26` | **4 字节小端 uint32 = f×100**（f/1.7=170、f/2.8=280、f/16=1600） | f/1.7→39.7、f/2.8→22.1、f/5.6→6.3、f/16→1.4，单调可逆 |
| 快门 `0x02/0x28` | **4 字节 `01 <分母> 80 00`**（1/100 = `01 64 80 00`） | 同一场景画面亮度 18 → 134 |
| 对焦区域 `0x02/0x30` | **8 字节 = 两个小端 float（0..1 归一化 x,y）** | 与 DJI GO 一致 |
| ISO `0x02/0x2A` | 1 字节码：3=100 4=200 5=400 6=800 7=1600 8=3200 | 3.0 ↔ 8.9 |

曝光模式 `0x02/0x1E`：**0=AUTO、1=M、2=S、3=A**；只有 M 档下 ISO / 光圈 / 快门三者同时生效。

### 模式已合并

面板的「曝光」页只保留 **统一手动 / AUTO** 两个选项：改 ISO、光圈或快门时，驱动会自动切到 M 档，不再需要用户理解 A/S/M。

### 抓包方法（复现用）

1. 手机 root，推 `frida-server` 到 `/data/local/tmp` 并启动
2. 手机连相机热点、打开 DJI GO 连上相机
3. `adb shell su -c "ss -tanp | grep 5678"` 找到持有 DUML 连接的 pid
4. Frida attach 该 pid，hook `libc send/sendto/write/writev/sendmsg`，按「首字节 0x55、长度 13..800」过滤，把 hex 落盘
5. 在 DJI GO 里操作，解析落盘的帧即可

注意：Osmo 热点同时只允许一个客户端，PC 和手机不能同时连。


## 原生 Windows 版（C# / WPF，推荐）

`osmo_win/` 是重写后的原生客户端：WPF + 独立解码线程，界面不再卡顿。

- 视频：`udt_cam.exe` 中继 → ffmpeg 解码 → `WriteableBitmap`（30 fps / 720p）
- 控制：手柄 `5678` 的 DUML 总线（C# 版 `Duml` / `OsmoBus`）
- 曝光：ISO / 快门 / 光圈统一在一个页面，选择即发，自动切 M 档
- 云台：画面拖动 + 方向按钮 + 回中
- 对焦：点画面即发归一化坐标

构建/运行：

```bat
cd osmo_win
dotnet build -c Release
bin\Release\net10.0-windows\OsmoWin.exe
```

依赖：`.NET 10 SDK`、`osmo_stream/bin/udt_cam.exe`、一个 `ffmpeg.exe`
（会自动找 Python 的 `imageio_ffmpeg` 自带版本）。

![原生 Windows 版](osmo_stream/docs/win_panel.png)

