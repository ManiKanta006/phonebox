<p align="center"><img src="../agent/PhoneBox.Agent/phonebox.ico" width="72" alt="Icono de PhoneBox"></p>

<h1 align="center">PhoneBox</h1>

<p align="center">
  <a href="../README.md">English</a> ·
  <a href="README.tr.md">Türkçe</a> ·
  <a href="README.de.md">Deutsch</a> ·
  <a href="README.fr.md">Français</a> ·
  <b>Español</b> ·
  <a href="README.it.md">Italiano</a> ·
  <a href="README.pt.md">Português</a> ·
  <a href="README.pt-BR.md">Português (Brasil)</a> ·
  <a href="README.ro.md">Română</a> ·
  <a href="README.nl.md">Nederlands</a> ·
  <a href="README.pl.md">Polski</a> ·
  <a href="README.ru.md">Русский</a> ·
  <a href="README.el.md">Ελληνικά</a> ·
  <a href="README.vi.md">Tiếng Việt</a> ·
  <a href="README.zh.md">中文 (简体)</a> ·
  <a href="README.ja.md">日本語</a> ·
  <a href="README.ko.md">한국어</a> ·
  <a href="README.id.md">Bahasa Indonesia</a> ·
  <a href="README.th.md">ไทย</a> ·
  <a href="README.uk.md">Українська</a> ·
  <a href="README.hi.md">हिन्दी</a> ·
  <a href="README.cs.md">Čeština</a> ·
  <a href="README.ar.md">العربية</a> ·
  <a href="README.fa.md">فارسی</a> ·
  <a href="README.zh-Hant.md">中文（繁體）</a>
</p>

<p align="center"><b>Convierte un teléfono Android antiguo en un panel de escritorio para tu ordenador.</b><br>
Estadísticas del PC, sesiones de programación con IA, música y controles táctiles por USB o Wi-Fi.<br>
Windows, Linux y macOS. Sin root, sin cuenta de PhoneBox ni servicio en la nube.</p>

<p align="center">
  <a href="https://ersinkoc.github.io/phonebox/"><b>Probar demo en vivo</b></a> ·
  <a href="#windows-installer"><b>Descargar para Windows</b></a> ·
  <a href="https://github.com/ersinkoc/phonebox/releases/latest"><b>Todas las descargas</b></a> ·
  <a href="#inicio-rápido"><b>Inicio rápido</b></a>
</p>

<p align="center">
  <a href="https://github.com/ersinkoc/phonebox/actions/workflows/build.yml"><img src="https://github.com/ersinkoc/phonebox/actions/workflows/build.yml/badge.svg" alt="Estado de compilación"></a>
  <a href="https://github.com/ersinkoc/phonebox/releases/latest"><img src="https://img.shields.io/github/v/release/ersinkoc/phonebox?label=release" alt="Última versión"></a>
  <img src="https://img.shields.io/badge/Windows%20%C2%B7%20Linux%20%C2%B7%20macOS-.NET%2010-512bd4" alt="Windows, Linux, macOS; .NET 10">
  <img src="https://img.shields.io/badge/Android-5%2B-3ddc84" alt="Android 5+">
  <a href="../LICENSE"><img src="https://img.shields.io/badge/license-MIT-blue" alt="Licencia MIT"></a>
</p>

<p align="center"><img src="hero-0.6.png" width="900" alt="PhoneBox en tres teléfonos"><br>
<sub>Diseños de ejemplo con datos de demostración.</sub></p>

PhoneBox combina una **aplicación Android** a pantalla completa con un ligero **agente de escritorio**. Diseña tu panel en un editor visual web: **140+ widgets**, **31 plantillas**, varias páginas y vista previa en vivo.

## Qué puedes hacer

| Uso | Qué aparece en el teléfono |
|---|---|
| **Monitorización del PC** | CPU, GPU, RAM, discos, red y ping; gráficos, detalles de GPU y control de procesos |
| **Programación con IA** | Cuotas de Claude, Codex y Antigravity; sesiones locales de Claude Code y Codex; revisiones de GitHub y estado CI |
| **Controles táctiles** | Atajos de apps y URL, macros; audio, micrófono, multimedia, OBS y sistema mediante [Control Deck](CONTROL-DECK.md) |
| **Uso diario** | Reproducción actual, radio por internet, relojes, clima, calendarios, notas, listas, pomodoro y temporizadores |
| **Automatización** | Webhooks, notificaciones, Home Assistant y reglas reactivas |

## Inicio rápido

### 1. Instalar el agente de escritorio

<a id="windows-installer"></a>

#### Instalador para Windows

Para **Windows 10/11 x64**, sin terminal:

1. Abre la [última versión](https://github.com/ersinkoc/phonebox/releases/latest) y, en **Assets**, descarga `PhoneBox-<version>-win-x64-setup.exe`.
2. Ejecútalo. No necesita permisos de administrador. Deja marcado **Start PhoneBox now** al final.
3. Haz doble clic en el icono de PhoneBox junto al reloj para abrir la configuración (por defecto, <http://127.0.0.1:8765>).

> **Windows puede mostrar una advertencia:** el instalador aún no está firmado, así que SmartScreen puede avisarte. Si lo descargaste de la página de versiones de este repositorio, elige **Más información → Ejecutar de todas formas** (*More info → Run anyway*). Si lo bloquea Smart App Control, esa opción no existe: mantén activada la protección y consulta las [advertencias de instalación](SETUP.md#quick-start).

El instalador no incluye adb, necesario para la conexión **USB**: ejecuta `winget install Google.PlatformTools` en un terminal o usa el script de instalación de abajo, que ofrece instalarlo. El **Wi-Fi** funciona sin adb.

El instalador tampoco instala la app del teléfono: con el teléfono conectado por USB, elige **General → Instalar app del teléfono** en la configuración.

#### Script de instalación

**Windows 10/11 x64** (PowerShell):

```powershell
irm https://raw.githubusercontent.com/ersinkoc/phonebox/main/setup.ps1 | iex
```

**Linux o macOS**:

```sh
curl -fsSL https://raw.githubusercontent.com/ersinkoc/phonebox/main/setup.sh | bash
```

La configuración se abre en <http://127.0.0.1:8765>. Consulta la [guía de instalación](SETUP.md).

### 2. Conectar el teléfono

| USB | Solo Wi-Fi |
|---|---|
| Activa **Opciones de desarrollador → Depuración USB** y conecta el cable. | Instala el APK de la [última versión](https://github.com/ersinkoc/phonebox/releases/latest), activa **Wi-Fi & Tailscale** y escanea el código QR. |

### 3. Personalizar

Abre <http://127.0.0.1:8765>, elige una plantilla en **Páginas**, organiza tus widgets en la cuadrícula 12×6 y pulsa **Guardar**.

## Documentación

| Guía | Contenido |
|---|---|
| [Instalación y conexiones](SETUP.md) | Opciones, USB, Wi-Fi, Tailscale, actualizaciones y solución de problemas |
| [Guía de usuario](GUIDE.md) | Plantillas, widgets, integraciones IA, editor, webhooks y reglas |
| [Apariencia](APPEARANCE.md) | Fuentes, superficies, preajustes y vista previa |
| [Control Deck](CONTROL-DECK.md) | Audio, multimedia, OBS, atajos y tareas |
| [Desarrollo](DEVELOPMENT.md) | Arquitectura, demo local, compilación y pruebas |
| [Privacidad](../PRIVACY.md) | Conexiones salientes y seguridad |

## Licencia

[MIT](../LICENSE)
