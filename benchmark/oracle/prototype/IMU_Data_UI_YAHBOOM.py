import struct
import serial
import time
import tkinter as tk
from tkinter import ttk
import csv
import os
import sys
import signal

class IMUGUI:
    # --- Constants for the data parsing ---
    PACKET_LENGTH = 11

    # --- Buffers for storing raw data from each packet type ---
    # These are initialized once and updated as new data arrives.
    ACCData = [0]*6
    GYROData = [0]*6
    AngleData = [0]*6
    
    # --- State machine variables for parsing a single packet ---
    start = 0 # Flag to indicate if we've seen the start byte (0x55)
    data_length = 0 # Countdown for the number of bytes remaining in the packet
    RxBuff = [0]*PACKET_LENGTH
    CheckSum = 0

    def __init__(self, root):
        self.root = root
        self.root.title("IMU Real-Time Monitor")

        # --- Instance variables to store the latest PROCESSED data (as tuples) ---
        self.acc = (0.0, 0.0, 0.0)
        self.gyro = (0.0, 0.0, 0.0)
        self.angle = (0.0, 0.0, 0.0)
        self.mag = ("N/A", "N/A", "N/A") # This sensor doesn't provide mag data

        # --- GUI Setup ---
        self.labels = {}
        for label_key, label_text in [
            ("accel", "Accel (g)"), 
            ("gyro", "Gyro (deg/s)"), 
            ("mag", "Mag (uT)"), 
            ("rpy", "RPY (deg)"), 
            ("time", "Time (s)")
        ]:
            ttk.Label(root, text=label_text, font=("Helvetica", 10, "bold")).pack(anchor="w", padx=10)
            self.labels[label_key] = ttk.Label(root, text="Waiting for data...", font=("Courier", 10))
            self.labels[label_key].pack(anchor="w", padx=10, pady=2)

        self.root.protocol("WM_DELETE_WINDOW", self.on_close)
        
        # --- Serial Port Setup ---
        self.hf_imu = None # Initialize to None
        try:
            # Check for available port or use a specific one
            self.hf_imu = serial.Serial(port='COM6', baudrate=9600, timeout=0.1)
            if self.hf_imu.is_open:
                print("✅ IMU connected on COM6")
            else:
                 raise serial.SerialException
        except serial.SerialException as e:
            print(f"❌ Failed to open serial port: {e}")
            self.labels["accel"].config(text="ERROR: Could not connect to IMU.")

        # --- CSV Logging Setup ---
        self.start_time = time.time()
        self.csv_file = open("imu_log_yahboom.csv", "w", newline='')
        self.csv_writer = csv.writer(self.csv_file)
        self.csv_writer.writerow(["time_elapsed", "ax", "ay", "az", "gx", "gy", "gz", "roll", "pitch", "yaw"])

        # Start the update loop
        self.update_serial()

    def GetDataDeal(self, list_buf):
        # Calculate checksum on the first 10 bytes
        calculated_checksum = sum(list_buf[0:10]) & 0xFF
        
        # Check if the received checksum (last byte) matches the calculated one
        if(list_buf[self.PACKET_LENGTH - 1] != calculated_checksum):
            print(f"Checksum error! Rx: {list_buf[self.PACKET_LENGTH - 1]}, Calc: {calculated_checksum}")
            return
            
        # Get the 6 data bytes
        data_payload = list_buf[2:8]

        # Process based on packet type
        if(list_buf[1] == 0x51): # Acceleration
            self.acc = self.get_acc(data_payload)
        elif(list_buf[1] == 0x52): # Gyroscope
            self.gyro = self.get_gyro(data_payload)
        elif(list_buf[1] == 0x53): # Angle
            ### CHANGED ###: Standardized variable name to self.angle (lowercase)
            self.angle = self.get_angle(data_payload)

        # After any new valid packet, update the GUI and log to the file
        self.update_gui_and_log()

    def update_serial(self):
        ### CHANGED ###: This entire function is rewritten to be non-blocking.
        if self.hf_imu and self.hf_imu.is_open:
            try:
                # Check how many bytes are waiting in the serial buffer
                if self.hf_imu.in_waiting > 0:
                    # Read all available bytes
                    data_bytes = self.hf_imu.read(self.hf_imu.in_waiting)
                    # Process each byte individually
                    for byte in data_bytes:
                        self.process_byte(byte)
            except Exception as e:
                print(f"Error reading from serial: {e}")
                self.on_close() # Close gracefully on error

        # Schedule the next call to this function. This creates the loop without freezing the GUI.
        self.root.after(20, self.update_serial)

    def process_byte(self, byte):
        ### CHANGED ###: Refined the state machine logic slightly for clarity
        if self.start == 0:
            if byte == 0x55:
                # Found the start of a packet
                self.start = 1
                self.RxBuff[0] = byte
                self.data_length = self.PACKET_LENGTH - 1 # Expect 10 more bytes
        else:
            # We are in the middle of reading a packet
            self.RxBuff[self.PACKET_LENGTH - self.data_length] = byte
            self.data_length -= 1
            if self.data_length == 0:
                # We have received a full packet
                self.GetDataDeal(self.RxBuff)
                self.start = 0 # Reset to look for the next header

    def update_gui_and_log(self):
        """
        This function updates the Tkinter labels with the latest sensor data
        and writes a new row to the CSV file.
        """
        # Format the data strings for display
        acc_str = f"X: {self.acc[0]:>8.3f}, Y: {self.acc[1]:>8.3f}, Z: {self.acc[2]:>8.3f}"
        gyro_str = f"X: {self.gyro[0]:>8.2f}, Y: {self.gyro[1]:>8.2f}, Z: {self.gyro[2]:>8.2f}"
        mag_str = "N/A" # This protocol doesn't provide magnetometer data
        rpy_str = f"R: {self.angle[0]:>8.2f}, P: {self.angle[1]:>8.2f}, Y: {self.angle[2]:>8.2f}"

        time_elapsed = time.time() - self.start_time
        time_str = f"{time_elapsed:.2f}"

        # Update the labels in the GUI window
        self.labels["accel"].config(text=acc_str)
        self.labels["gyro"].config(text=gyro_str)
        self.labels["mag"].config(text=mag_str)
        self.labels["rpy"].config(text=rpy_str)
        self.labels["time"].config(text=time_str)
        
        # Write to CSV
        self.csv_writer.writerow([
            f"{time_elapsed:.4f}",
            self.acc[0], self.acc[1], self.acc[2],
            self.gyro[0], self.gyro[1], self.gyro[2],
            self.angle[0], self.angle[1], self.angle[2]
        ])
        # Force the data to be written to the file immediately
        self.csv_file.flush()

    # --- Static methods for data conversion ---
    @staticmethod
    def get_acc(datahex):
        ### CHANGED ###: The method now correctly receives a 6-element list
        axl, axh, ayl, ayh, azl, azh = datahex
        k_acc = 16.0
        acc_x = (axh << 8 | axl) / 32768.0 * k_acc
        acc_y = (ayh << 8 | ayl) / 32768.0 * k_acc
        acc_z = (azh << 8 | azl) / 32768.0 * k_acc
        if acc_x >= k_acc: acc_x -= 2 * k_acc
        if acc_y >= k_acc: acc_y -= 2 * k_acc
        if acc_z >= k_acc: acc_z -= 2 * k_acc
        return acc_x, acc_y, acc_z

    @staticmethod
    def get_gyro(datahex):
        ### CHANGED ###: The method now correctly receives a 6-element list
        wxl, wxh, wyl, wyh, wzl, wzh = datahex
        k_gyro = 2000.0
        gyro_x = (wxh << 8 | wxl) / 32768.0 * k_gyro
        gyro_y = (wyh << 8 | wyl) / 32768.0 * k_gyro
        gyro_z = (wzh << 8 | wzl) / 32768.0 * k_gyro
        if gyro_x >= k_gyro: gyro_x -= 2 * k_gyro
        if gyro_y >= k_gyro: gyro_y -= 2 * k_gyro
        if gyro_z >= k_gyro: gyro_z -= 2 * k_gyro
        return gyro_x, gyro_y, gyro_z

    @staticmethod
    def get_angle(datahex):
        ### CHANGED ###: The method now correctly receives a 6-element list
        rxl, rxh, ryl, ryh, rzl, rzh = datahex
        k_angle = 180.0
        angle_x = (rxh << 8 | rxl) / 32768.0 * k_angle
        angle_y = (ryh << 8 | ryl) / 32768.0 * k_angle
        angle_z = (rzh << 8 | rzl) / 32768.0 * k_angle
        if angle_x >= k_angle: angle_x -= 2 * k_angle
        if angle_y >= k_angle: angle_y -= 2 * k_angle
        if angle_z >= k_angle: angle_z -= 2 * k_angle
        return angle_x, angle_y, angle_z

    def on_close(self):
        print("🛑 Closing program...")
        if self.csv_file:
            self.csv_file.close()
            print("✅ CSV file closed.")
        if self.hf_imu and self.hf_imu.is_open:
            self.hf_imu.close()
            print("✅ Serial port closed.")
        self.root.destroy()

if __name__ == "__main__":
    root = tk.Tk()
    app = IMUGUI(root)
    root.mainloop()