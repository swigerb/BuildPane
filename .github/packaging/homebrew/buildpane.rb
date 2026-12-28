class Buildpane < Formula
  desc "Manage local GitHub Actions runners with a live terminal dashboard"
  homepage "https://github.com/swigerb/BuildPane"
  url "@OSX_ARM64_URL@"
  version "@VERSION@"
  sha256 "@OSX_ARM64_SHA256_LOWER@"
  license "MIT"

  on_macos do
    on_intel do
      url "@OSX_X64_URL@"
      sha256 "@OSX_X64_SHA256_LOWER@"
    end
  end

  on_linux do
    on_arm do
      url "@LINUX_ARM64_URL@"
      sha256 "@LINUX_ARM64_SHA256_LOWER@"
    end
    on_intel do
      url "@LINUX_X64_URL@"
      sha256 "@LINUX_X64_SHA256_LOWER@"
    end
  end

  def install
    bin.install "buildpane"
    prefix.install "LICENSE", "THIRD-PARTY-NOTICES.txt"
  end

  test do
    assert_match version.to_s, shell_output("#{bin}/buildpane --version")
  end
end
