Maki for Linux (community build)

This build is not tested on every distribution. Docker is the supported way to run Maki on a
server; this tarball is for machines without Docker, such as a Proxmox LXC container.

Quick start
  ./Maki.Api
  then open http://localhost:8990 and create the administrator account.

Maki keeps its database, settings and logs in ~/.config/Maki unless MAKI_CONFIG_DIR says
otherwise. The first start downloads the MangaBaka metadata database: about 350 MB to download
and 3.5 GB on disk.

Running it as a service
  sudo useradd --system --home /var/lib/maki --create-home maki
  sudo cp -r . /opt/maki && sudo chown -R maki:maki /opt/maki
  sudo cp maki.service /etc/systemd/system/
  sudo systemctl daemon-reload && sudo systemctl enable --now maki
The service needs read and write access to your manga library folders.

Sources that need a browser
  MangaFire and TopManhua download a headless browser (about 100 MB) the first time they are
  used. The browser needs some system libraries. If Health reports that it will not start,
  install them once with (Debian and Ubuntu; elsewhere, install the packages it names):
    sudo ./install-browser-deps.sh
  Both sources also need FlareSolverr.

JPEG XL for upscaled pages
  Server upscaling saves colour pages as JPEG XL with the libjxl files beside Maki.Api. They are
  built on Ubuntu 24.04 and need glibc 2.39 or newer (Ubuntu 24.04, Debian 13, Fedora 40 or later).
  On an older system they do not load and colour pages are saved as WebP instead, which works the
  same in the reader. Settings > Server upscaling shows which one you have.

OpenVINO for server upscaling (x64 only)
  The openvino folder beside Maki.Api lets server upscaling run Maki 2x and Maki 2x HQ on
  OpenVINO. With upscaling on, Maki measures it against ONNX Runtime once in the background and
  switches to it only when it is at least 5% faster on your CPU. The arm64 build does not include it and always uses ONNX
  Runtime.

Intel GPU for server upscaling (x64 only, untested on bare metal)
  With upscaling on, Maki uses a discrete Intel GPU such as an Arc card (not an integrated one)
  when the service user can open it and the OpenCL loader is installed (Debian and Ubuntu):
    sudo apt install ocl-icd-libopencl1
    sudo usermod -aG render maki
  If the distribution's intel-opencl-icd package is installed, Maki uses that driver. Otherwise the
  first use downloads Intel's GPU runtime from Intel's releases on GitHub: about 110 MB, about
  430 MB in the config folder. Until it is ready, and whenever the GPU fails, pages run on the CPU.

Updating
  Maki tells you in Settings when a new version is out. Stop the service, replace the files in
  /opt/maki with the new tarball's, and start it again. Your data in the config folder is kept.
