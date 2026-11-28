import type { Metadata } from "next";
import "./globals.css";
import { SystemStatusBanner } from "@/components/SystemStatusBanner";

export const metadata: Metadata = {
  title: "ECFD",
  description: "Live call protection",
};

export default function RootLayout({ children }: { children: React.ReactNode }) {
  return (
    <html lang="en">
      <body className="bg-page text-ink font-sans antialiased">
        <SystemStatusBanner />
        {children}
      </body>
    </html>
  );
}
