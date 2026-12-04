# LanDesk

LanDesk 是面向 Windows 的局域网键鼠共享项目。把鼠标推过主控机的屏幕边缘，即可使用同一套键鼠操作另一台设备。连接、配对和控制都在本地网络完成。

当前提供键鼠共享、设备配对、断线自动回收和可选的管理员窗口控制。文件传输和剪贴板共享是项目内的独立模块，尚未开放使用。

## 连接两台设备

要求 Windows 11 或 Windows 10 22H2 x64，两台设备须能通过局域网 IPv4 互访。可以使用同一个路由器或 Windows 移动热点。

1. 在两台设备上运行同一版本的 LanDesk，打开 Run-LanDesk.cmd。
2. 主控机选择主机，输入其用于连接的本机 IPv4。受控机选择副机，输入该主机 IPv4。
3. 首次连接时，在副机输入主机显示的八位配对码。后续连接使用已保存的设备身份。
4. 把主控机的鼠标推向右侧屏幕边缘即可穿屏。副屏在左侧时，主控机用下面的命令启动。

    .\LanDesk.exe host HOST_IPV4 --left

按 **Ctrl+Alt+F12** 立即取回控制，终端内按 **Ctrl+C** 退出。如果要更换已配对设备，两端启动时加 --pair，并在两端确认新的配对。

### 防火墙与网络

主机仅监听选择的 IPv4 地址，端口为 **TCP 44821**。如 Windows 防火墙拦截入站连接，可在主机的管理员 PowerShell 中，从源码目录运行：

    .\tools\Allow-LanDesk.ps1 -LocalAddress HOST_IPV4 -GuestAddress GUEST_IPV4 -Program PATH_TO_EXE

规则仅匹配指定程序、网卡和两台设备地址，并在时限结束后清除。访客网络的客户端隔离、跨网段访问策略或本地路由可能阻止两机直连，请选择允许设备互访的网络。

### 管理员窗口

普通模式使用普通权限输入代理。若确实需要操作管理员窗口，请先安装经过核验的构建，再在需要授权的设备上由同一登录账户批准 UAC。键鼠代理获得管理员权限，网络进程仍以普通权限运行。

将构建输出的文件打成平铺 ZIP 后，在管理员 PowerShell 中运行：

    .\tools\Install-LanDesk.ps1 -Package PATH_TO_ZIP -Sha256 VERIFIED_SHA256

升级已有安装时，先退出 LanDesk，再加上 -ReplaceExisting。随后从普通 PowerShell 启动：

    & "$env:ProgramFiles\LanDesk\LanDesk.exe" host HOST_IPV4 --admin-input

副机将 host 换成 guest。退出程序即结束本次授权。锁屏、登录界面和 UAC 安全桌面由本机操作。

## 架构

| 组件 | 职责 |
|---|---|
| LanDesk | 连接管理、SPAKE2+ 配对、身份保存及控制会话 |
| LanDesk.Core | 双向 TLS、协议分帧与输入焦点租期 |
| LanDeskInput | Windows 键鼠捕获、注入、显示器坐标和本机看门狗 |
| LanDeskInputBroker | 经本机授权运行的输入代理，通过受限命名管道接收命令 |
| LanDeskPairing | 通过 BoringSSL 实现配对所需的密码学运算 |

首次配对使用一次性配对码，将双方的证书 SHA-256 指纹绑定到握手中。后续连接使用双向 TLS 和保存的指纹进行身份认证。Windows 11 优先协商 TLS 1.3，Windows 10 22H2 使用受限密码套件的 TLS 1.2。网络断开、失去输入租期或本机取回控制时，代理解除远程输入。详细协议和模块边界见 [架构设计](DESIGN.md)。

运行数据按当前用户保存在 %LOCALAPPDATA%\LanDesk，证书私钥由 Windows CNG 保管。

## 从源码构建

需要 .NET 10 SDK、CMake 和 Visual Studio 2022 的 C++ 桌面开发工具。将 BoringSSL 源码准备到独立目录并切换到提交 e21d41adebab907208009fc3bae496411841683e，再从仓库根目录运行：

    powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File tools/Build-LanDesk.ps1 -BoringSslSource PATH_TO_BORINGSSL

构建输出位于 artifacts/win-x64。复制时保留整个目录，托管程序集和原生 DLL 须放在一起。

LanDesk 使用 [MIT 许可证](LICENSE)。构建输出包含 BoringSSL 的许可证文本。
